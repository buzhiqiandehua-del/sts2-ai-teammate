#!/usr/bin/env python3
"""Directive v1.3.0 Phase 1 verification suite (#5.313):
1. PostSimCandidateFeatures5_313:
   - Schema version & exact feature name/dimension alignment (cand_f=39, ctx_f=12)
   - Sensitivity to SimExtraDamage, kills, board_cleared, Vulnerable/Weak/Poison/Doom/Stun,
     self post-sim block/str/power/team-block
   - Safe enemy HP clamping (999,999,999 HP enemy strictly clamped at MaxSafeEnemyHp=2000)
2. beam_candidates JSONL schema extension:
   - Legacy 8-arg BuildBeamCandidatesJson backwards compatibility
   - Extended 12-arg BuildBeamCandidatesJson: decision_id, decision_seq, is_rerank_flipped,
     feat_ver, ctx_f (12 dims), base_score vs pre_total_score, steps with @tgt, cf (39 dims, <=3 decimals), 8 candidates
3. AITEAMMATE_FORCE_BRANCH parser & headless-only branch selector:
   - 4-part "turn:actor:seq:rank" and 3-part "turn:actor:rank" (default seq=0)
   - Invalid input rejection
   - Strictly inert when isHeadlessActive=false, exact match + bounds guard when true
4. C# 5 syntax redline check + 3-DLL SHA-256 parity + 3 frozen weights SHA-256 invariance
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

TOUCHED_CS = [
    REPO / "src" / "PostSimCandidateFeatures5_313.cs",
    REPO / "src" / "BattleTraceRecorder.cs",
    REPO / "src" / "P2DecisionEngine.cs",
]

FROZEN_WEIGHT_HASHES = {
    "nnue_value_weights.json": "d5cbe1a6c2a5de591670844cbe271ac5892d4eff659752b80cfbb680e001dc83",
    "combat_cross_attn_weights.json": "57879037593fd88f72dcbad9353a0023c58e8c6e2c2821c4b96f70719d753e54",
    "cross_attn_draft_weights.json": "261760c9d2d6101ac772e5ec2cb9fe182ff626f16f20805e00210379de14dd4e",
    "deepsets_draft_weights.json": "8aab1b062b2c84509dfbef6313cc6e962bb1e6af290841ed38906dc4bb3ccd6e",
}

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


CS_HARNESS = r"""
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

public static class Test5313Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[CS PASS] " + msg); }
        else { _fail++; Console.WriteLine("[CS FAIL] " + msg); }
    }

    static T Uninit<T>()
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
            t = t.BaseType;
        }
    }

    static Creature MakeCreature(int hp, int maxHp, int block)
    {
        Creature c = Uninit<Creature>();
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        SetFieldOrProp(c, "_powers", new List<PowerModel>());
        return c;
    }

    static Player MakePlayer(ulong netId, int hp, int maxHp, int block)
    {
        Player p = Uninit<Player>();
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        Creature c = MakeCreature(hp, maxHp, block);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        return p;
    }

    static int FindFeatureIdx(string[] names, string target)
    {
        for (int i = 0; i < names.Length; i++)
        {
            if (names[i] == target) return i;
        }
        return -1;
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
        string outJsonPath = args[0];

        // 1. Schema constants
        Check(PostSimCandidateFeatures5_313.FeatureSchemaVersion == "postsim_v1",
            "Schema version is postsim_v1");
        Check(PostSimCandidateFeatures5_313.CandFeatureNames.Length == PostSimCandidateFeatures5_313.CandFeatureDim
            && PostSimCandidateFeatures5_313.CandFeatureDim == 39,
            "CandFeatureDim == 39 matches CandFeatureNames.Length");
        Check(PostSimCandidateFeatures5_313.CtxFeatureNames.Length == PostSimCandidateFeatures5_313.CtxFeatureDim
            && PostSimCandidateFeatures5_313.CtxFeatureDim == 12,
            "CtxFeatureDim == 12 matches CtxFeatureNames.Length");

        // Build synthetic 2P CombatState with 2 enemies (40 HP + 10 block, 60 HP + 0 block)
        CombatState cs = Uninit<CombatState>();
        SetFieldOrProp(cs, "<RoundNumber>k__BackingField", 3);
        Player p1 = MakePlayer(1UL, 60, 80, 5);
        Player p2 = MakePlayer(2UL, 45, 70, 0);
        var allies = new List<Creature> { p1.Creature, p2.Creature };
        Creature e0 = MakeCreature(40, 40, 10);
        Creature e1 = MakeCreature(60, 60, 0);
        var enemies = new List<Creature> { e0, e1 };
        SetFieldOrProp(cs, "_allies", allies);
        SetFieldOrProp(cs, "_enemies", enemies);

        // Context features
        float[] ctx = new float[PostSimCandidateFeatures5_313.CtxFeatureDim];
        PostSimCandidateFeatures5_313.ExtractContextFeatures(cs, p2, ctx);
        Check(Math.Abs(ctx[0] - (45.0f / 70.0f)) < 1e-4f, "ctx self_hp_ratio matches 45/70");
        Check(Math.Abs(ctx[1] - (3.0f / 15.0f)) < 1e-4f, "ctx round_norm matches 3/15");
        Check(Math.Abs(ctx[2] - (2.0f / 4.0f)) < 1e-4f, "ctx party_size_norm matches 2/4");
        Check(Math.Abs(ctx[3] - (1.0f / 3.0f)) < 1e-4f, "ctx alive_allies_norm matches 1/3");

        // Candidate A: baseline (no damage, no debuffs)
        var nodeBase = new NativeTacticalRlEngine.BeamNode
        {
            Energy = 3,
            Steps = new List<NativePlannedAction>(),
            Sim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 }
        };
        float[] fBase = new float[PostSimCandidateFeatures5_313.CandFeatureDim];
        PostSimCandidateFeatures5_313.PostSimCandidateSummary sBase;
        PostSimCandidateFeatures5_313.ExtractCandidateFeatures(cs, p2, nodeBase, fBase, out sBase);

        // Candidate B: deal 30 dmg to e0 (breaks 10 block + 20 HP), add Vuln + Weak + Poison + Stun to e1, +12 block, +2 str
        var simB = new LearnedValueStore.SimCombatOverlay
        {
            SimEnergy = 1,
            SimActorBlock = 12,
            SimCardsPlayedThisTurn = 2,
            SimStrengthDelta = 2,
            SimPowerInvestmentValue = 25.0,
            SimTeamBlockGained = 6
        };
        simB.SimExtraDamage[e0] = 30;
        simB.SimAddedVulnerable.Add(e1);
        simB.SimAddedWeak.Add(e1);
        simB.SimPoisonAdded[e1] = 9;
        simB.SimDoomAdded[e1] = 15;
        simB.SimEnemyStunned.Add(e1);
        var nodeB = new NativeTacticalRlEngine.BeamNode { Energy = 1, Steps = new List<NativePlannedAction>(), Sim = simB };
        float[] fB = new float[PostSimCandidateFeatures5_313.CandFeatureDim];
        PostSimCandidateFeatures5_313.PostSimCandidateSummary sB;
        PostSimCandidateFeatures5_313.ExtractCandidateFeatures(cs, p2, nodeB, fB, out sB);

        int idxRemHp = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "rem_enemy_total_hp_norm");
        int idxDmg = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "enemy_dmg_total_norm");
        int idxKills = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "kills");
        int idxBoardClr = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "board_cleared");
        int idxVuln = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "added_vuln_cnt");
        int idxWeak = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "added_weak_cnt");
        int idxPoison = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "added_poison_cum");
        int idxDoom = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "added_doom_total");
        int idxStun = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "stunned_cnt");
        int idxBlk = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "post_block");
        int idxStr = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "str_delta");
        int idxTeamBlk = FindFeatureIdx(PostSimCandidateFeatures5_313.CandFeatureNames, "team_block_gained_norm");

        Check(fB[idxRemHp] < fBase[idxRemHp], "SimExtraDamage lowers rem_enemy_total_hp_norm");
        Check(fB[idxDmg] > fBase[idxDmg] && Math.Abs(fB[idxDmg] - 0.30f) < 1e-4f, "enemy_dmg_total_norm reflects 30 dmg -> 0.30");
        Check(fB[idxVuln] > 0f && fB[idxWeak] > 0f && fB[idxPoison] > 0f && fB[idxDoom] > 0f && fB[idxStun] > 0f,
            "Debuff & stun features respond positively");
        Check(fB[idxBlk] > fBase[idxBlk] && fB[idxStr] > 0f && fB[idxTeamBlk] > 0f,
            "Self block, str_delta, team_block_gained respond positively");
        Check(!sB.BoardCleared && fB[idxBoardClr] == 0f, "board_cleared == 0 when enemies survive");

        // Candidate C: kill both enemies (50 dmg to e0, 60 dmg to e1) -> board_cleared == 1
        var simC = new LearnedValueStore.SimCombatOverlay { SimEnergy = 0, SimCardsPlayedThisTurn = 3 };
        simC.SimExtraDamage[e0] = 50;
        simC.SimExtraDamage[e1] = 60;
        var nodeC = new NativeTacticalRlEngine.BeamNode { Energy = 0, Steps = new List<NativePlannedAction>(), Sim = simC };
        float[] fC = new float[PostSimCandidateFeatures5_313.CandFeatureDim];
        PostSimCandidateFeatures5_313.PostSimCandidateSummary sC;
        PostSimCandidateFeatures5_313.ExtractCandidateFeatures(cs, p2, nodeC, fC, out sC);
        Check(sC.BoardCleared && fC[idxBoardClr] == 1f, "board_cleared == 1 when all enemies killed");
        Check(sC.Kills == 2 && Math.Abs(fC[idxKills] - (2.0f / 3.0f)) < 1e-4f, "kills == 2 reflected in cand_f");
        Check(fC[idxRemHp] == 0f, "rem_enemy_total_hp_norm == 0 when board cleared");

        // Candidate D: abnormal 999,999,999 HP enemy clamping
        CombatState csHuge = Uninit<CombatState>();
        SetFieldOrProp(csHuge, "<RoundNumber>k__BackingField", 2);
        Creature eHuge = MakeCreature(999999999, 999999999, 0);
        SetFieldOrProp(csHuge, "_allies", allies);
        SetFieldOrProp(csHuge, "_enemies", new List<Creature> { eHuge });
        var simHuge = new LearnedValueStore.SimCombatOverlay { SimEnergy = 1 };
        simHuge.SimExtraDamage[eHuge] = 42;
        var nodeHuge = new NativeTacticalRlEngine.BeamNode { Energy = 1, Steps = new List<NativePlannedAction>(), Sim = simHuge };
        float[] fHuge = new float[PostSimCandidateFeatures5_313.CandFeatureDim];
        PostSimCandidateFeatures5_313.PostSimCandidateSummary sHuge;
        PostSimCandidateFeatures5_313.ExtractCandidateFeatures(csHuge, p2, nodeHuge, fHuge, out sHuge);
        Check(sHuge.RemEnemyTotalHpClamped == PostSimCandidateFeatures5_313.MaxSafeEnemyHp,
            "999,999,999 HP enemy clamped to MaxSafeEnemyHp (2000)");
        Check(Math.Abs(fHuge[idxRemHp] - (2000.0f / 250.0f)) < 1e-4f,
            "rem_enemy_total_hp_norm == 8.0 for clamped 999,999,999 HP enemy");
        Check(Math.Abs(fHuge[idxDmg] - 0.42f) < 1e-4f,
            "enemy_dmg_total_norm still accurately reflects 42 dmg against 999M HP enemy");
        bool allFinite = true;
        for (int i = 0; i < fHuge.Length; i++)
        {
            if (float.IsNaN(fHuge[i]) || float.IsInfinity(fHuge[i])) allFinite = false;
        }
        Check(allFinite, "All 39 cand_f values finite under 999,999,999 HP stress test");

        // 2. beam_candidates JSON serialization (legacy + extended 8-cand)
        var traceItems = new List<BattleTraceRecorder.BeamCandidateTraceItem>();
        for (int ci = 0; ci < 8; ci++)
        {
            var it = new BattleTraceRecorder.BeamCandidateTraceItem
            {
                Rank = ci,
                BaseScore = 40.0 - ci,
                PreTotalScore = 42.5 - ci,
                HasPreTotalScore = true,
                NnueRes = 2.5,
                RerankRes = (ci == 1) ? 5.0 : 0.0,
                FinalScore = (ci == 1) ? 46.5 : (42.5 - ci),
                SelfNetLoss = ci * 1.5,
                AllyMaxNetLoss = 3.0,
                EnemyDmgTotal = 30.0 - ci,
                Kills = (ci == 0) ? 1 : 0,
                CandFeatures = (ci == 0) ? fB : fC
            };
            it.Steps.Add("BASH@0");
            it.Steps.Add("DEFEND_IRONCLAD");
            traceItems.Add(it);
        }
        string legacyJson = BattleTraceRecorder.BuildBeamCandidatesJson(3, 2UL, "IRONCLAD", 0, 1.5, 100, 12, traceItems);
        string extJson = BattleTraceRecorder.BuildBeamCandidatesJson(
            3, 2UL, "IRONCLAD", 1, 4.0, 100, 12, traceItems,
            2, true, ctx, PostSimCandidateFeatures5_313.FeatureSchemaVersion);
        File.WriteAllText(outJsonPath, legacyJson + "\n" + extJson + "\n", Encoding.UTF8);
        Check(extJson.Contains("\"decision_id\":\"t3_a2_s2\"") && extJson.Contains("\"is_rerank_flipped\":true"),
            "Extended beam_candidates JSON contains decision_id and is_rerank_flipped");

        // 3. AITEAMMATE_FORCE_BRANCH parser & headless-only selector
        NativeTacticalRlEngine.CounterfactualBranchSpec spec;
        Check(NativeTacticalRlEngine.TryParseForceBranchSpec("3:2:1:4", out spec)
            && spec.Turn == 3 && spec.ActorNetId == 2UL && spec.DecisionSeq == 1 && spec.CandRank == 4,
            "Parsed 4-part AITEAMMATE_FORCE_BRANCH=3:2:1:4");
        Check(NativeTacticalRlEngine.TryParseForceBranchSpec("5:1002:2", out spec)
            && spec.Turn == 5 && spec.ActorNetId == 1002UL && spec.DecisionSeq == 0 && spec.CandRank == 2,
            "Parsed 3-part AITEAMMATE_FORCE_BRANCH=5:1002:2 with default seq=0");
        Check(!NativeTacticalRlEngine.TryParseForceBranchSpec("", out spec)
            && !NativeTacticalRlEngine.TryParseForceBranchSpec("0:2:0", out spec)
            && !NativeTacticalRlEngine.TryParseForceBranchSpec("3:2:-1", out spec)
            && !NativeTacticalRlEngine.TryParseForceBranchSpec("bad:input", out spec),
            "Rejected malformed AITEAMMATE_FORCE_BRANCH values");

        var cfList = new List<NativeTacticalRlEngine.BeamNode> { nodeBase, nodeB, nodeC };
        NativeTacticalRlEngine.BeamNode forcedNode;
        int forcedRank;
        Check(!NativeTacticalRlEngine.TryMatchAndSelectCounterfactualBranch(false, "3:2:0:2", 3, 2UL, 0, cfList, out forcedNode, out forcedRank),
            "Counterfactual branch strictly inert when isHeadlessActive=false");
        Check(NativeTacticalRlEngine.TryMatchAndSelectCounterfactualBranch(true, "3:2:0:2", 3, 2UL, 0, cfList, out forcedNode, out forcedRank)
            && object.ReferenceEquals(forcedNode, nodeC) && forcedRank == 2,
            "Counterfactual branch selects exact rank 2 node when headless matches");
        Check(NativeTacticalRlEngine.TryMatchAndSelectCounterfactualBranch(true, "3:2:1", 3, 2UL, 0, cfList, out forcedNode, out forcedRank)
            && object.ReferenceEquals(forcedNode, nodeB) && forcedRank == 1,
            "3-part AITEAMMATE_FORCE_BRANCH hits seq=0 and selects rank 1");
        Check(!NativeTacticalRlEngine.TryMatchAndSelectCounterfactualBranch(true, "3:2:0:5", 3, 2UL, 0, cfList, out forcedNode, out forcedRank),
            "Counterfactual branch safely skips when candRank >= candidates.Count");
        Check(!NativeTacticalRlEngine.TryMatchAndSelectCounterfactualBranch(true, "3:2:1:1", 3, 2UL, 0, cfList, out forcedNode, out forcedRank),
            "Counterfactual branch does not trigger on decisionSeq mismatch");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. Check 3-DLL SHA-256 parity
    h_repo = sha256_file(REPO_DLL)
    h_game = sha256_file(GAME_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    check(h_repo == h_game == h_scratch, f"3-DLL SHA-256 identical ({h_repo[:16]}...)")

    # 2. Check frozen weights unchanged
    for fname, expected_hash in FROZEN_WEIGHT_HASHES.items():
        actual_hash = sha256_file(MOD_DIR / fname)
        check(actual_hash == expected_hash, f"Frozen weight unchanged: {fname}")

    # 3. Compile and run C# harness
    runner_cs = SCRATCH_DIR / "Test5313Runner.cs"
    runner_exe = SCRATCH_DIR / "Test5313Runner.exe"
    trace_out = SCRATCH_DIR / "test_5_313_trace_out.jsonl"
    runner_cs.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll",
        "System.Runtime.dll", "System.Collections.dll", "System.Linq.dll",
        "System.Console.dll", "System.Runtime.Serialization.Formatters.dll",
        "GodotSharp.dll", "sts2.dll",
    ]
    cmd = [CSC, "/nostdlib", "/noconfig", "/target:exe", "/utf8output", "/nowarn:1685,1701,1702", f"/out:{runner_exe}"]
    for r in refs:
        p = STS2_DIR / r
        if p.exists():
            cmd.append(f"/r:{p}")
    cmd.append(f"/r:{SCRATCH_DLL}")
    cmd.append(str(runner_cs))

    res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    check(res.returncode == 0, f"Compiled C# test harness (exit={res.returncode})")
    if res.returncode != 0:
        print(res.stdout)
        print(res.stderr)
        return 1

    runtime_cfg = SCRATCH_DIR / "Test5313Runner.runtimeconfig.json"
    runtime_cfg.write_text(json.dumps({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
        }
    }), encoding="utf-8")

    run_res = subprocess.run(
        [DOTNET, "exec", str(runner_exe), str(trace_out)],
        capture_output=True, text=True, encoding="utf-8", errors="replace",
    )
    print(run_res.stdout.strip())
    if run_res.stderr.strip():
        print(run_res.stderr.strip())
    check(run_res.returncode == 0, f"C# test harness passed (exit={run_res.returncode})")

    # 4. Validate emitted JSONL
    lines = [ln for ln in trace_out.read_text(encoding="utf-8-sig").splitlines() if ln.strip()]
    check(len(lines) == 2, f"Emitted 2 JSONL lines (got {len(lines)})")
    if len(lines) == 2:
        leg = json.loads(lines[0])
        ext = json.loads(lines[1])
        check(leg["ev"] == "beam_candidates" and len(leg["candidates"]) == 8,
              "Legacy overload valid JSON with 8 candidates")
        check(ext["decision_id"] == "t3_a2_s2" and ext["decision_seq"] == 2,
              "Extended JSON has decision_id=t3_a2_s2 and decision_seq=2")
        check(ext["is_rerank_flipped"] is True, "Extended JSON has is_rerank_flipped=true")
        check(ext["feat_ver"] == "postsim_v1", "Extended JSON has feat_ver=postsim_v1")
        check(isinstance(ext["ctx_f"], list) and len(ext["ctx_f"]) == 12,
              "Extended JSON has 12-dim ctx_f")
        c0 = ext["candidates"][0]
        check(abs(c0["base_score"] - 40.0) < 1e-4 and abs(c0["pre_total_score"] - 42.5) < 1e-4,
              "Candidate distinguishes base_score (40.0) vs pre_total_score (42.5)")
        check(c0["steps"] == ["BASH@0", "DEFEND_IRONCLAD"],
              "Candidate steps preserve @tgt notation")
        check(isinstance(c0["cf"], list) and len(c0["cf"]) == 39,
              "Candidate has 39-dim cf vector")
        # Verify compact <=3 decimal formatting in raw JSON
        cf_match = re.search(r'"cf":\[([^\]]+)\]', lines[1])
        max_dec = 0
        if cf_match:
            for tok in cf_match.group(1).split(","):
                if "." in tok:
                    max_dec = max(max_dec, len(tok.split(".")[1]))
        check(max_dec <= 3, f"Compact cf floats have <= 3 decimals (max={max_dec})")

    print(f"\n=== Summary: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
