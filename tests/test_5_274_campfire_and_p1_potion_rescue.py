#!/usr/bin/env python3
"""Directive #5.274 (Co-op Campfire Calibration + Emergency P1 Potion Rescue):
1. Static audit:
   - src/P1EmergencyPotionRescue.cs C# 5 safe, uses BattleTraceRecorder.SafePrint, wired in build.ps1,
     LocalDuoHost.cs (TickP2NativeCombat), and ReloadGenerationWatchdog5_262.cs.
   - AlphaDefectMacroEngine.cs & QuestSemantics.cs wire anti-overflow (<50% fullHeal) + co-op
     Act 1 / Act 2-3 thresholds and -0.65 heal bias.
   - Zero modifications to .onnx/.json weight files; dual-side AiTeammate.dll SHA256 identical.
2. Offline C# test harness (Test5274Runner):
   - Campfire overflow guard (>= 75% HP or missingHp < 50% fullHeal blocks Rest -> picks Smith).
   - Co-op Act 1 normal (50% block, 40% allow), Act 1 Boss (62% block, 50% allow), Act 2 Boss (70% block, 55% allow).
   - QuestSemantics.ScoreRestSiteOptionWithState synced with anti-overflow & co-op thresholds.
   - P1EmergencyPotionRescue never wastes potion before P1 ends turn with energy / 0-cost defense left.
   - Lethal rescue picks GhostInAJar > BlockPotion targeting P1; falls back to FirePotion/WeakPotion
     against top threat enemy when no ally potion exists.
   - Fortifier blocked when P1 Block==0; allowed when Block>0 breaks lethal.
   - Per-(CombatGen, Round, BotNetId) execution guard & 600ms debounce prevent repeat loop.
"""

from __future__ import annotations

import hashlib
import json
import re
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_DLL = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core\AiTeammate.dll")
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


def strip_comments_and_strings(cs: str) -> str:
    no_comments = re.sub(r"//.*", "", cs)
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;
using AiTeammate.AlphaDefect;

public static class Test5274Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // --- Task 1: Co-op Campfire Calibration & Anti-Overflow ---
        // 1A: High HP (>= 75%) OR missingHp < fullHeal * 0.50 (70/80 -> missing=10 < 24*0.5=12)
        bool blk75 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.76, true, 19, 24, 0, 19, 0, true, true);
        // Suppose MaxHp=200, CurHp=142 (0.71 < 0.75, missing=58), Nominal=60 + RegalPillow Extra=60 -> fullHeal=120, 58 < 60 => overflow!
        bool blkOverflowUnder75 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.71, true, 58, 60, 60, 58, 1, true, false);
        // 70/80 with fullHeal=24 -> missing=10 < 12 -> blocked even if ratio treated below 75% (e.g. 58/80? 70/80 is also >= 75%)
        bool blk70Of80 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(70.0 / 80.0, true, 10, 24, 0, 10, 0, true, true);
        Check(blk75 && blkOverflowUnder75 && blk70Of80,
            "Campfire anti-overflow blocks >=75% HP and missingHp < 50% fullHeal");

        // 1B: Act 1 Normal (coop): 50% blocked, 40% allowed
        bool act1Mid50 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.50, true, 24, 24, 0, 40, 0, false, true);
        bool act1Mid40 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.40, true, 24, 24, 0, 48, 0, false, true);
        Check(act1Mid50 && !act1Mid40, "Act 1 mid-act coop blocks 50% HP and allows 40% HP");

        // 1C: Act 1 Boss (coop): 62% blocked, 50% allowed
        bool act1Boss62 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.62, true, 24, 24, 0, 30, 0, true, true);
        bool act1Boss50 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.50, true, 24, 24, 0, 40, 0, true, true);
        Check(act1Boss62 && !act1Boss50, "Act 1 before-boss coop blocks 62% HP and allows 50% HP");

        // 1D: Act 2 Boss (coop): 70% blocked, 55% allowed
        bool act2Boss70 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.70, true, 24, 24, 0, 24, 1, true, true);
        bool act2Boss55 = AlphaDefectMacroEngine.ShouldBlockRestHealForSmith(0.55, true, 24, 24, 0, 36, 1, true, true);
        Check(act2Boss70 && !act2Boss55, "Act 2 before-boss coop blocks 70% HP and allows 55% HP");

        // 1E: Co-op healthy-team logit bias (-0.65 on Heal when minAllyHpRatio >= 0.60)
        double biasedHeal = AlphaDefectMacroEngine.ApplyCoopRestLogitBias(2.0, true, true, 0.72);
        double unbiasedHealLowAlly = AlphaDefectMacroEngine.ApplyCoopRestLogitBias(2.0, true, true, 0.45);
        double unbiasedSmith = AlphaDefectMacroEngine.ApplyCoopRestLogitBias(2.0, false, true, 0.72);
        Check(Math.Abs(biasedHeal - 1.35) < 1e-6
            && Math.Abs(unbiasedHealLowAlly - 2.0) < 1e-6
            && Math.Abs(unbiasedSmith - 2.0) < 1e-6,
            "Co-op logit bias applies -0.65 to Heal when minAllyHpRatio >= 0.60");

        // 1F: QuestSemantics fallback parity
        RestSiteState qs = new RestSiteState { TeammateExists = true };
        double qOverflowHeal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", qs, 70.0 / 80.0, 0.90, 4, 10.0, true, 70, 0, 10, 24, true);
        double qSmithPlain = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", qs, 70.0 / 80.0, 0.90, 4, 10.0, true, 70, 0, 10, 24, true);
        double qAct1Mid50Heal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", qs, 0.50, 0.90, 4, 10.0, false, 40, 0, 40, 24, true);
        double qAct1Mid40Heal = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", qs, 0.40, 0.90, 4, 10.0, false, 32, 0, 48, 24, true);
        Check(qOverflowHeal < qSmithPlain && qAct1Mid50Heal < qSmithPlain && qAct1Mid40Heal > qSmithPlain,
            "QuestSemantics RestSiteDecisionEvaluator mirrors overflow and Act 1 coop thresholds cleanly");

        // --- Task 2: Emergency P1 Potion Rescue ---
        var enemyLethal = new List<P1EmergencyPotionRescue.EnemyThreatSnapshot>
        {
            new P1EmergencyPotionRescue.EnemyThreatSnapshot { EnemyIndex = 0, Name = "JawWorm", EffectiveHp = 18, IncomingDamageToP1 = 18, HasWeak = false, HasArtifact = false },
            new P1EmergencyPotionRescue.EnemyThreatSnapshot { EnemyIndex = 1, Name = "Louse", EffectiveHp = 10, IncomingDamageToP1 = 4, HasWeak = false, HasArtifact = false }
        };
        var potGhostAndBlock = new List<P1EmergencyPotionRescue.PotionCandidateSnapshot>
        {
            new P1EmergencyPotionRescue.PotionCandidateSnapshot { SlotIndex = 0, PotionId = "BLOCK_POTION", TargetsAlly = true },
            new P1EmergencyPotionRescue.PotionCandidateSnapshot { SlotIndex = 1, PotionId = "GHOST_IN_A_JAR", TargetsAlly = true }
        };

        // 2A: P1 NOT ready & still has Energy -> NEVER steal potion
        var dStillActing = P1EmergencyPotionRescue.EvaluateRescueFromSnapshot(
            true, true, false, 2, false, 12, 80, 0, false, 0, 18, false, potGhostAndBlock, enemyLethal);
        var dZeroCostDef = P1EmergencyPotionRescue.EvaluateRescueFromSnapshot(
            true, true, false, 0, true, 12, 80, 0, false, 0, 18, false, potGhostAndBlock, enemyLethal);
        Check(!dStillActing.ShouldAct && !dZeroCostDef.ShouldAct,
            "Never throws rescue potion while P1 has energy or playable 0-cost defense card");

        // 2B: P1 ready + lethal (12 HP, 0 Blk vs 18 Inc) -> GhostInAJar wins priority over BlockPotion targeting P1
        var dGhost = P1EmergencyPotionRescue.EvaluateRescueFromSnapshot(
            true, true, true, 0, false, 12, 80, 0, false, 0, 18, false, potGhostAndBlock, enemyLethal);
        Check(dGhost.ShouldAct && dGhost.SlotIndex == 1 && dGhost.PotionId == "GHOST_IN_A_JAR" && dGhost.TargetIsP1,
            "Prioritizes GhostInAJar onto P1 cleanly under lethal threat");

        // 2C: BlockPotion saves lethal when GhostInAJar not held
        var potBlockOnly = new List<P1EmergencyPotionRescue.PotionCandidateSnapshot>
        {
            new P1EmergencyPotionRescue.PotionCandidateSnapshot { SlotIndex = 0, PotionId = "BLOCK_POTION", TargetsAlly = true }
        };
        var dBlock = P1EmergencyPotionRescue.EvaluateRescueFromSnapshot(
            true, true, false, 0, false, 12, 80, 0, false, 0, 18, false, potBlockOnly, enemyLethal);
        Check(dBlock.ShouldAct && dBlock.SlotIndex == 0 && dBlock.PotionId == "BLOCK_POTION" && dBlock.TargetIsP1,
            "Triggers BlockPotion onto P1 when P1 at 0 energy & no 0-cost defense faces lethal");

        // 2D: No ally potion -> FirePotion kills JawWorm (EHP 18 <= 20) & removes lethal threat
        var potFire = new List<P1EmergencyPotionRescue.PotionCandidateSnapshot>
        {
            new P1EmergencyPotionRescue.PotionCandidateSnapshot { SlotIndex = 2, PotionId = "FIRE_POTION", TargetsEnemy = true }
        };
        var dFire = P1EmergencyPotionRescue.EvaluateRescueFromSnapshot(
            true, true, true, 0, false, 12, 80, 0, false, 0, 22, false, potFire, enemyLethal);
        Check(dFire.ShouldAct && dFire.SlotIndex == 2 && !dFire.TargetIsP1 && dFire.TargetEnemyIndex == 0,
            "Throws FirePotion at top threatening enemy to kill & save P1 from lethal");

        // 2E: No ally/kill potion -> WeakPotion mitigates lethal damage (16 -> 12 < 14 eHP) on unweakened enemy
        var enemyWeakTest = new List<P1EmergencyPotionRescue.EnemyThreatSnapshot>
        {
            new P1EmergencyPotionRescue.EnemyThreatSnapshot { EnemyIndex = 0, Name = "GremlinNob", EffectiveHp = 60, IncomingDamageToP1 = 16, HasWeak = false, HasArtifact = false }
        };
        var potWeak = new List<P1EmergencyPotionRescue.PotionCandidateSnapshot>
        {
            new P1EmergencyPotionRescue.PotionCandidateSnapshot { SlotIndex = 0, PotionId = "WEAK_POTION", TargetsEnemy = true }
        };
        var dWeak = P1EmergencyPotionRescue.EvaluateRescueFromSnapshot(
            true, true, true, 0, false, 14, 80, 0, false, 0, 16, true, potWeak, enemyWeakTest);
        Check(dWeak.ShouldAct && dWeak.PotionId == "WEAK_POTION" && !dWeak.TargetIsP1 && dWeak.TargetEnemyIndex == 0,
            "Throws WeakPotion at unweakened threat enemy to save P1 from lethal");

        // 2F: Fortifier strictly rejected when P1 CurrentBlock == 0, allowed when CurrentBlock == 10 saves lethal vs 25 dmg
        var potFortifier = new List<P1EmergencyPotionRescue.PotionCandidateSnapshot>
        {
            new P1EmergencyPotionRescue.PotionCandidateSnapshot { SlotIndex = 0, PotionId = "FORTIFIER", TargetsAlly = true }
        };
        var dFort0 = P1EmergencyPotionRescue.EvaluateRescueFromSnapshot(
            true, true, true, 0, false, 12, 80, 0, false, 0, 18, false, potFortifier, enemyLethal);
        var dFort10 = P1EmergencyPotionRescue.EvaluateRescueFromSnapshot(
            true, true, true, 0, false, 12, 80, 10, false, 0, 25, false, potFortifier, enemyLethal);
        Check(!dFort0.ShouldAct && dFort10.ShouldAct && dFort10.PotionId == "FORTIFIER" && dFort10.TargetIsP1,
            "Fortifier rejected at P1 Block=0 and accepted at P1 Block=10 when tripling block breaks lethal");

        // 2G: Once-per-(CombatGen, Round, BotNetId) + 600ms debounce guard
        P1EmergencyPotionRescue.ResetAll();
        bool allow1 = P1EmergencyPotionRescue.CanBotExecuteRescuePotion(1, 2, 2UL, 1000L);
        P1EmergencyPotionRescue.MarkRescuePotionExecuted(1, 2, 2UL, 1000L);
        bool blockedSameRound = P1EmergencyPotionRescue.CanBotExecuteRescuePotion(1, 2, 2UL, 5000L);
        bool blockedDebounce = P1EmergencyPotionRescue.CanBotExecuteRescuePotion(1, 3, 2UL, 1200L);
        bool allowedNextRound = P1EmergencyPotionRescue.CanBotExecuteRescuePotion(1, 3, 2UL, 2000L);
        bool allowedOtherBot = P1EmergencyPotionRescue.CanBotExecuteRescuePotion(1, 2, 3UL, 1100L);
        P1EmergencyPotionRescue.ResetAll();
        bool allowedAfterReset = P1EmergencyPotionRescue.CanBotExecuteRescuePotion(1, 2, 2UL, 1100L);
        Check(allow1 && !blockedSameRound && !blockedDebounce && allowedNextRound && allowedOtherBot && allowedAfterReset,
            "Round limit, 600ms debounce, per-bot isolation, and ResetAll behave cleanly");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    rescue_path = REPO / "src" / "P1EmergencyPotionRescue.cs"
    eng_path = REPO / "src" / "AlphaDefect" / "AlphaDefectMacroEngine.cs"
    qs_path = REPO / "src" / "QuestSemantics.cs"
    ldh_path = REPO / "src" / "LocalDuoHost.cs"
    wd_path = REPO / "src" / "ReloadGenerationWatchdog5_262.cs"
    build_path = REPO / "build.ps1"

    check(rescue_path.exists(), "src/P1EmergencyPotionRescue.cs exists")
    rescue_cs = rescue_path.read_text(encoding="utf-8")
    rescue_code = strip_comments_and_strings(rescue_cs)
    check("GD.Print(" not in rescue_code and "GD.PrintErr(" not in rescue_code,
          "P1EmergencyPotionRescue.cs uses BattleTraceRecorder.SafePrint without bare GD.Print")
    for tok in ("?.", "?[", "nameof(", "out var ", "out _", "$\""):
        check(tok not in rescue_code, f"P1EmergencyPotionRescue.cs C# 5 safe (no '{tok}')")

    eng_cs = eng_path.read_text(encoding="utf-8")
    qs_cs = qs_path.read_text(encoding="utf-8")
    ldh_cs = ldh_path.read_text(encoding="utf-8")
    wd_cs = wd_path.read_text(encoding="utf-8")
    build_ps1 = build_path.read_text(encoding="utf-8")

    check("ApplyCoopRestLogitBias" in eng_cs and "missingHp < fullHeal * 0.50" in eng_cs,
          "AlphaDefectMacroEngine.cs includes anti-overflow and co-op rest logit bias")
    check("missingHp < fullHealAmount * 0.50" in qs_cs and "blockCoopCalibrated" in qs_cs,
          "QuestSemantics.cs includes matching anti-overflow and co-op campfire thresholds")
    check("TryP1EmergencyPotionRescueForBots" in ldh_cs and "P1EmergencyPotionRescue.ResetAll();" in ldh_cs
          and "P1EmergencyPotionRescue.ResetAll();" in wd_cs,
          "LocalDuoHost & Watchdog wire P1EmergencyPotionRescue lifecycle cleanly")
    check("P1EmergencyPotionRescue.cs" in build_ps1, "build.ps1 compiles src/P1EmergencyPotionRescue.cs")

    check(REPO_DLL.exists() and GAME_DLL.exists() and sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
          f"Dual-side AiTeammate.dll SHA256 match ({GAME_DLL})")

    # Confirm zero weight/protected DLL modifications in git status
    gs = subprocess.run(["git", "-C", str(REPO), "status", "-s"], capture_output=True, text=True, check=True)
    for forbidden in ("card_scores.json", "SpireStrategist.dll", "CombatSolver.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(forbidden not in gs.stdout, f"Protected file/asset '{forbidden}' untouched in git status")

    # Compile & run C# Test5274Runner
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5274Runner.cs"
    exe_path = scratch_bin / "Test5274Runner.exe"
    rc_path = scratch_bin / "Test5274Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{REPO_DLL}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    proc = subprocess.run([DOTNET, "exec", str(exe_path)], capture_output=True, text=True, check=False)
    print(proc.stdout)
    if proc.stderr:
        print(proc.stderr)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0, f"C# Test5274Runner exited rc={proc.returncode}")

    print(f"\n[test_5_274_campfire_and_p1_potion_rescue] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
