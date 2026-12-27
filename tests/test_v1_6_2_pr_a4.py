#!/usr/bin/env python3
"""Directive v1.6.2 PR-A4 offline verification suite.

Covers all 4 PR-A4 tasks + engineering redlines:
1. ENRAGE_POWER 3-layer penalty elimination & survival attenuation (TEST_SUBJECT):
   - Act3GlorySemantics skips GloryMechanics.EnrageSkillCost in 2P+ AI co-op (1P unchanged).
   - ComputeEnrageSkillPenalty4PPure attenuates/zeroes high-crisis defensive Skills while
     retaining real penalty on non-blocking filler Skills.
   - ComputeEnrage4PTerminalPenaltyPure zeroes defensive Skills under >=30% HP or Vulnerable
     crisis while heavily penalizing filler Skills; 1P & ObserverMode stay 0.0.
2. ARTIFACT_POWER full-chain debuff potion anti-wall (AEONGLASS):
   - PotionTactics.Evaluate vetoes pure debuff potions when TargetArtifactAmount >= 2 in 2P+,
     penalizes TargetArtifactAmount == 1, and leaves 1P untouched.
   - P2DecisionEngine.SimulatePotionDebuffAgainstArtifactPure consumes Artifact without
     falsely landing debuffs when Artifact >= 1.
3. DECIMILLIPEDE PR-A4.1 negative guardrail (potion unlock reverted) & cooperative focus-fire:
   - PotionRoomPolicy5_190 enforces IsBossApproach hold lock for 4P non-lethal ENERGY/ATTACK/SKILL/SWIFT
     potions (no Decimillipede relaxation), and FAIRY_IN_A_BOTTLE remains denied.
   - Source guardrails verify removal of IsDecimillipedeHighPressure4P*,
     IsDecimillipedeTempoPotionToken, ComputeDecimillipedePotionBoostPure, the 0.25x opportunity-cost
     discount, and the non-Boss terminal potion tempo bonus.
   - Act2BossTactics5_200.EvaluateDecimillipedeCoopFocusPure coordinates 4P focus-fire and
     overkill redirect via blackboard planned damage (0 in 1P/ObserverMode).
4. Non-model log & polling noise reduction:
   - BattleTraceRecorder turn_end_state reads rs.CurrentActIndex directly.
   - LocalDuoHost.ShouldLogInCombatChooseCardScreenPure deduplicates repeated polls per screen.
5. Engineering redlines:
   - 3 AiTeammate.dll copies have identical SHA-256.
   - Zero diff on mod/*.json, CombatNnueEvaluator5_193.cs, CombatCrossAttnReranker5_226.cs.
"""

from __future__ import annotations

import hashlib
import json
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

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


CS_RUNNER = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;

public static class TestV162PrA4Runner
{
    public static int Main(string[] args)
    {
        string modDir = args[0];
        string stsDir = args[1];
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string p1 = Path.Combine(modDir, dllName);
            if (File.Exists(p1)) return Assembly.LoadFrom(p1);
            string p2 = Path.Combine(stsDir, dllName);
            if (File.Exists(p2)) return Assembly.LoadFrom(p2);
            return null;
        };
        Type t = typeof(TestV162PrA4Runner).Assembly.GetType("RunnerBody");
        MethodInfo m = t.GetMethod("RunAll", BindingFlags.Public | BindingFlags.Static);
        return (int)m.Invoke(null, null);
    }
}

public static class RunnerBody
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    public static int RunAll()
    {
        // ====================================================================
        // Task 1: ENRAGE_POWER 4P expansion & terminal attenuation
        // ====================================================================
        // 1A. High crisis (25/60 = 41.7% HP) with 12 Block -> expansion penalty drops to 0.0
        double expCrisisDef = LearnedValueStore.ComputeEnrageSkillPenalty4PPure(3, 1, 12.0, 25, 60, false);
        Check(expCrisisDef == 0.0, "T1: 4P expansion high-crisis defensive skill penalty == 0 (got " + expCrisisDef + ")");

        // 1B. Vulnerable crisis with 8 Block -> expansion penalty drops to 0.0
        double expVulnDef = LearnedValueStore.ComputeEnrageSkillPenalty4PPure(3, 1, 8.0, 12, 70, true);
        Check(expVulnDef == 0.0, "T1: 4P expansion Vulnerable defensive skill penalty == 0 (got " + expVulnDef + ")");

        // 1C. Pure filler skill (0 Block) -> keeps light positive penalty (not 3x blowup)
        double expFiller = LearnedValueStore.ComputeEnrageSkillPenalty4PPure(3, 1, 0.0, 25, 60, false);
        Check(expFiller >= 18.0 && expFiller <= 35.0, "T1: 4P expansion filler skill keeps bounded penalty (got " + expFiller + ")");

        // 1D. 1P legacy ComputeEnrageSkillPenalty5260 unchanged
        double exp1P = LearnedValueStore.ComputeEnrageSkillPenalty5260(3, 1, 0.0, 25, 60);
        Check(Math.Abs(exp1P - 57.0) < 0.01, "T1: 1P legacy ComputeEnrageSkillPenalty5260 exact 57.0 (got " + exp1P + ")");

        // 1E. 4P Terminal: 2 defensive skills blocking 18 of 25 incoming (60 HP) -> 0.0 penalty
        double termDefCrisis = CrossTurnBossPredictor5_325.ComputeEnrage4PTerminalPenaltyPure(
            4, false, 2, 0, 3, 4, 1, true, false, false, 18.0, 25.0, 60, false);
        Check(termDefCrisis == 0.0, "T1: 4P terminal crisis defensive skills penalty == 0 (got " + termDefCrisis + ")");

        // 1F. 4P Terminal: 2 pure filler skills -> strong penalty (>= 100)
        double termFiller = CrossTurnBossPredictor5_325.ComputeEnrage4PTerminalPenaltyPure(
            4, false, 2, 2, 3, 4, 1, true, false, false, 0.0, 25.0, 60, false);
        Check(termFiller >= 100.0, "T1: 4P terminal filler skills heavily penalized (got " + termFiller + ")");

        // 1G. 1P & ObserverMode terminal penalty always 0.0
        double term1P = CrossTurnBossPredictor5_325.ComputeEnrage4PTerminalPenaltyPure(
            1, false, 2, 2, 3, 1, 1, true, false, false, 0.0, 25.0, 60, false);
        double termObs = CrossTurnBossPredictor5_325.ComputeEnrage4PTerminalPenaltyPure(
            4, true, 2, 2, 3, 4, 1, true, false, false, 0.0, 25.0, 60, false);
        Check(term1P == 0.0 && termObs == 0.0, "T1: 1P & ObserverMode terminal Enrage penalty == 0");

        // ====================================================================
        // Task 2: ARTIFACT_POWER full-chain debuff potion anti-wall
        // ====================================================================
        string[] debuffPotions = new string[] {
            "VULNERABLE_POTION", "WEAK_POTION", "POISON_POTION",
            "BEETLE_JUICE", "SHACKLING_POTION", "POTION_OF_BINDING"
        };
        for (int i = 0; i < debuffPotions.Length; i++)
        {
            var ctx4P = new PotionContext();
            ctx4P.PotionId = debuffPotions[i];
            ctx4P.IsMpCoopActive = true;
            ctx4P.PartySize = 4;
            ctx4P.IsBossOrElite = true;
            ctx4P.IsBossRoom = true;
            ctx4P.Incoming = 24.0;
            ctx4P.TeamIncoming = 48.0;
            ctx4P.IncomingHits = 2;
            ctx4P.TeamIncomingHits = 4;
            ctx4P.TargetHasArtifact = true;
            ctx4P.TargetArtifactAmount = 6;
            PotionDecision dec4P = PotionTactics.Evaluate(ctx4P);
            Check(dec4P.Veto && dec4P.Score <= -999.0,
                "T2: 4P " + debuffPotions[i] + " vetoed vs Artifact=6 (reason=" + dec4P.Reason + ")");
        }

        // 2B. Artifact == 1 in 4P: WEAK_POTION penalized vs 0 Artifact
        var ctxArt0 = new PotionContext();
        ctxArt0.PotionId = "WEAK_POTION";
        ctxArt0.IsMpCoopActive = true;
        ctxArt0.PartySize = 4;
        ctxArt0.IsBossOrElite = true;
        ctxArt0.Incoming = 24.0;
        ctxArt0.TargetArtifactAmount = 0;
        var ctxArt1 = new PotionContext();
        ctxArt1.PotionId = "WEAK_POTION";
        ctxArt1.IsMpCoopActive = true;
        ctxArt1.PartySize = 4;
        ctxArt1.IsBossOrElite = true;
        ctxArt1.Incoming = 24.0;
        ctxArt1.TargetHasArtifact = true;
        ctxArt1.TargetArtifactAmount = 1;
        PotionDecision decArt0 = PotionTactics.Evaluate(ctxArt0);
        PotionDecision decArt1 = PotionTactics.Evaluate(ctxArt1);
        Check(!decArt1.Veto && decArt1.Score <= decArt0.Score - 50.0,
            "T2: 4P WEAK_POTION vs Artifact=1 heavily penalized (" + decArt1.Score + " vs " + decArt0.Score + ")");

        // 2C. 1P zero intrusion: Artifact=6 does NOT veto in 1P
        var ctx1P = new PotionContext();
        ctx1P.PotionId = "VULNERABLE_POTION";
        ctx1P.IsMpCoopActive = false;
        ctx1P.PartySize = 1;
        ctx1P.IsBossOrElite = true;
        ctx1P.Incoming = 20.0;
        ctx1P.TargetHasArtifact = true;
        ctx1P.TargetArtifactAmount = 6;
        PotionDecision dec1P = PotionTactics.Evaluate(ctx1P);
        Check(!dec1P.Veto, "T2: 1P VULNERABLE_POTION unaffected by 4P Artifact gate");

        // 2D. Beam simulation Artifact consumption pure check
        int remArt, landed;
        NativeTacticalRlEngine.SimulatePotionDebuffAgainstArtifactPure(6, 1, out remArt, out landed);
        Check(remArt == 5 && landed == 0, "T2: Sim Artifact=6, 1 debuff -> rem=5, landed=0");
        NativeTacticalRlEngine.SimulatePotionDebuffAgainstArtifactPure(1, 1, out remArt, out landed);
        Check(remArt == 0 && landed == 0, "T2: Sim Artifact=1, 1 debuff -> rem=0, landed=0");
        NativeTacticalRlEngine.SimulatePotionDebuffAgainstArtifactPure(1, 2, out remArt, out landed);
        Check(remArt == 0 && landed == 1, "T2: Sim Artifact=1, 2 debuffs (Binding) -> rem=0, landed=1");
        NativeTacticalRlEngine.SimulatePotionDebuffAgainstArtifactPure(0, 1, out remArt, out landed);
        Check(remArt == 0 && landed == 1, "T2: Sim Artifact=0, 1 debuff -> rem=0, landed=1");

        // ====================================================================
        // Task 3 (PR-A4.1): DECIMILLIPEDE potion unlock reverted (negative guardrail) & coop focus-fire
        // ====================================================================
        string[] decPotions = new string[] { "ENERGY_POTION", "ATTACK_POTION", "SKILL_POTION", "SWIFT_POTION" };
        for (int i = 0; i < decPotions.Length; i++)
        {
            var g4 = new PotionGateInput5_190();
            g4.Room = PotionRoomKind5_190.Normal;
            g4.IsBossApproach = true;
            g4.PartySize = 4;
            g4.TeamHpRatio = 0.68;
            g4.TeamUnblocked = 35.0;
            g4.PotionToken = decPotions[i];
            g4.ActorHp = 50;
            g4.TotalIncoming = 18.0;
            Check(!PotionRoomPolicy5_190.Allows(g4),
                "T3-revert: 4P BossApproach strictly denies " + decPotions[i] + " (no Decimillipede unlock)");

            var g1 = new PotionGateInput5_190();
            g1.Room = PotionRoomKind5_190.Normal;
            g1.IsBossApproach = true;
            g1.PartySize = 1;
            g1.PotionToken = decPotions[i];
            g1.ActorHp = 50;
            g1.TotalIncoming = 18.0;
            Check(!PotionRoomPolicy5_190.Allows(g1),
                "T3-revert: 1P still denies " + decPotions[i] + " under Normal/BossApproach");
        }

        // FAIRY_IN_A_BOTTLE remains Denied even in Elite
        var gFairy = new PotionGateInput5_190();
        gFairy.Room = PotionRoomKind5_190.Elite;
        gFairy.PartySize = 4;
        gFairy.PotionToken = "FAIRY_IN_A_BOTTLE";
        gFairy.PotionIsRevive = true;
        Check(!PotionRoomPolicy5_190.Allows(gFairy), "T3: FAIRY_IN_A_BOTTLE still Denied in Elite");

        // 3B. Decimillipede 4P cooperative focus-fire via blackboard
        double focusPile = Act2BossTactics5_200.EvaluateDecimillipedeCoopFocusPure(
            4, false, 50, 160, 28.0, 0.0, false, false, true);
        double focusSplit = Act2BossTactics5_200.EvaluateDecimillipedeCoopFocusPure(
            4, false, 50, 160, 0.0, 28.0, false, false, true);
        double focusOverkill = Act2BossTactics5_200.EvaluateDecimillipedeCoopFocusPure(
            4, false, 25, 160, 30.0, 0.0, false, false, true);
        double focus1P = Act2BossTactics5_200.EvaluateDecimillipedeCoopFocusPure(
            1, false, 50, 160, 28.0, 0.0, true, true, true);
        Check(focusPile >= 18.0 && focusSplit < 0.0 && focusOverkill < 0.0 && focus1P == 0.0,
            "T3: Decimillipede 4P focus-fire pile=" + focusPile + " split=" + focusSplit
            + " overkill=" + focusOverkill + " 1P=" + focus1P);

        // ====================================================================
        // Task 4: NChooseACardSelectionScreen in-combat log dedup
        // ====================================================================
        var seen = new HashSet<string>();
        bool first = LocalDuoHost.ShouldLogInCombatChooseCardScreenPure(seen, 98765UL, 3, "STRIKE");
        bool dup1 = LocalDuoHost.ShouldLogInCombatChooseCardScreenPure(seen, 98765UL, 3, "STRIKE");
        bool dup2 = LocalDuoHost.ShouldLogInCombatChooseCardScreenPure(seen, 98765UL, 3, "STRIKE");
        bool nextScreen = LocalDuoHost.ShouldLogInCombatChooseCardScreenPure(seen, 98766UL, 3, "STRIKE");
        Check(first && !dup1 && !dup2 && nextScreen,
            "T4: NChooseACardSelectionScreen logs once per screen instance and resets on new screen");

        Console.WriteLine(string.Format("C# SUMMARY: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests() -> None:
    with tempfile.TemporaryDirectory(prefix="test_pra4_") as tmp:
        tmp_dir = Path(tmp)
        cs_path = tmp_dir / "TestV162PrA4Runner.cs"
        exe_path = tmp_dir / "TestV162PrA4Runner.exe"
        rc_path = tmp_dir / "TestV162PrA4Runner.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll",
            "System.Linq.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{REPO_DLL}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd.append(f"/r:{rp}")
        cmd.append(str(cs_path))

        res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        check(res.returncode == 0, f"Compile C# PR-A4 test harness (rc={res.returncode})")
        if res.returncode != 0:
            print(res.stdout)
            print(res.stderr)
            return

        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [str(STS2_DIR)],
            }
        }), encoding="utf-8")

        run_res = subprocess.run(
            [DOTNET, "exec", str(exe_path), str(REPO_DLL.parent), str(STS2_DIR)],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
        print(run_res.stdout.strip())
        if run_res.stderr.strip():
            print(run_res.stderr.strip())
        check(run_res.returncode == 0, f"Execute C# PR-A4 unit tests (rc={run_res.returncode})")


def run_source_and_binary_guardrails() -> None:
    # 1. 3x DLL SHA-256 consistency
    h_repo = sha256_file(REPO_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    h_game = sha256_file(GAME_DLL)
    check(
        h_repo == h_scratch == h_game,
        f"3x AiTeammate.dll SHA-256 identical ({h_repo[:16]}...)",
    )

    # 2. mod/*.json strictly zero diff
    diff_json = subprocess.run(
        ["git", "diff", "--name-only", "main", "--", "mod/*.json"],
        cwd=str(REPO),
        capture_output=True,
        text=True,
    )
    check(
        diff_json.returncode == 0 and diff_json.stdout.strip() == "",
        "Frozen weights mod/*.json zero diff vs main",
    )

    # 3. Frozen model Act readers strictly untouched
    diff_nn = subprocess.run(
        [
            "git",
            "diff",
            "main",
            "--",
            "src/CombatNnueEvaluator5_193.cs",
            "src/CombatCrossAttnReranker5_226.cs",
        ],
        cwd=str(REPO),
        capture_output=True,
        text=True,
    )
    act_touched = any(
        ln.startswith(("+", "-"))
        and not ln.startswith(("+++", "---"))
        and ("ReadActFromRunState" in ln or "rs.Act" in ln or '"Act"' in ln)
        for ln in diff_nn.stdout.splitlines()
    )
    check(
        diff_nn.returncode == 0 and not act_touched,
        "CombatNnueEvaluator5_193.ReadActFromRunState & CombatCrossAttnReranker5_226 rs.Act untouched",
    )

    # 4. Act3GlorySemantics skips EnrageSkillCost in 2P+ AI co-op
    act3_src = (REPO / "src" / "Act3GlorySemantics.cs").read_text(encoding="utf-8")
    check(
        "isMpCoopEnrage" in act3_src and "if (!isMpCoopEnrage && enrage > 0 && isSkill && effDamage <= 0.0)" in act3_src,
        "Act3GlorySemantics guards GloryMechanics.EnrageSkillCost to skip 2P+ AI co-op",
    )

    # 5. BattleTraceRecorder turn_end_state uses rs.CurrentActIndex
    btr_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")
    check(
        "act = rs.CurrentActIndex;" in btr_src and 'GetProperty("Act")' not in btr_src,
        "BattleTraceRecorder turn_end_state reads rs.CurrentActIndex directly (zero reflection)",
    )

    # 6. PR-A4.1 negative guardrails: DECIMILLIPEDE potion unlock completely removed
    prp_src = (REPO / "src" / "PotionRoomPolicy5_190.cs").read_text(encoding="utf-8")
    p2_src = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8")
    removed_symbols = [
        "IsDecimillipedeHighPressure4P",
        "IsDecimillipedeHighPressure4PPure",
        "IsDecimillipedeTempoPotionToken",
        "ComputeDecimillipedePotionBoostPure",
        "decHighPressure4P",
    ]
    for sym in removed_symbols:
        check(
            sym not in prp_src and sym not in btr_src and sym not in p2_src,
            f"PR-A4.1: removed {sym} from PotionRoomPolicy/BattleTraceRecorder/P2DecisionEngine",
        )
    check(
        "potOppCost *= 0.25" not in p2_src,
        "PR-A4.1: P2DecisionEngine no longer applies 0.25x potion opportunity cost discount",
    )
    check(
        "Math.Min(18.0, node.Sim.SimPotionsUsedCount * 10.0)" not in p2_src,
        "PR-A4.1: P2DecisionEngine no longer applies non-Boss Decimillipede terminal potion bonus",
    )


def main() -> int:
    run_source_and_binary_guardrails()
    run_cs_tests()
    print(f"\nTOTAL: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
