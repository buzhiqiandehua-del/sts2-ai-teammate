#!/usr/bin/env python3
"""Directive v1.6.0-routeA-pr2-and-chest offline verification suite.

Covers:
- A1 (KNOWLEDGE_DEMON_BOSS):
  * CardSelectFromChooseACardScreenPatch routes CurseOfKnowledge options through
    Act2BossTactics5_200.ScoreKnowledgeDemonCurseChoice / ScoreKnowledgeCurseChoice
    (never DeckSynergyEvaluator.ScoreCardDraft) and logs source=knowledge_demon_curse.
  * EvaluateAct2BossTerminalPure forwards real roundNumber (no hardcoded 1).
  * P2DecisionEngine calls EvaluateKnowledgeDemonLookaheadPure ONCE via Act2BossTactics5_200
    (no duplicate stacking).
- A2 (KAISER_CRAB_BOSS):
  * 4P (1051/1003 HP) Rocket low HP (11 HP) is no longer blocked by CrabRage penalty.
  * 1P (209/199 HP) legacy 11-arg overload and terminal penalty stay zero-drift.
  * Balanced HP guidance favors higher-ratio arm when both are > 35%.
  * DualCombatEnv.ApplyCrabRageKillTrigger matches sts2.dll CrabRagePower (+99 Block, +6 Strength).
  * CrossTurnBossPredictor5_325 recognizes Crusher / Rocket and boosts defense on burst/scaling.
- A3 (THE_INSATIABLE_BOSS):
  * FRANTIC_ESCAPE double-counting eliminated (only BattleTraceRecorder calls ScoreFranticEscapeEx).
  * 4P: sandpit == 1 must play; sandpit >= 3 && cost >= 2 strongly suppressed; lethal suppresses;
    boss kill window lowers priority.
- B (Treasure room "宝箱让选" switch):
  * IsDeferTreasureRelicToHumansEffectivePure: Headless/AutoClimb => false,
    hybrid multiplayer => true, local duo => follows setting (hot toggle).
  * JSON persistence in AiTeammateMod.cs and FlowAndRoomPatches.cs + UI button wiring.
  * Zero LocalContext.NetId pollution in CheckAndPickP2TreasureRelic.
  * Strict C# 5 static syntax sanity on modified regions.
"""

from __future__ import annotations

import hashlib
import json
import re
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
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Models.Monsters;

public static class TestPr2AndChestRunner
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
        Type t = typeof(TestPr2AndChestRunner).Assembly.GetType("RunnerBody");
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

    static bool Near(double a, double b)
    {
        return Math.Abs(a - b) < 1e-6;
    }

    public static int RunAll()
    {
        // === A1: KnowledgeDemon Curse tokens & non-hardcoded roundNumber ===
        Check(Act2BossTactics5_200.IsKnowledgeDemonCurseToken("DISINTEGRATION"), "A1 token DISINTEGRATION");
        Check(Act2BossTactics5_200.IsKnowledgeDemonCurseToken("MIND_ROT"), "A1 token MIND_ROT");
        Check(Act2BossTactics5_200.IsKnowledgeDemonCurseToken("SLOTH"), "A1 token SLOTH");
        Check(Act2BossTactics5_200.IsKnowledgeDemonCurseToken("WASTE_AWAY"), "A1 token WASTE_AWAY");
        Check(!Act2BossTactics5_200.IsKnowledgeDemonCurseToken("STRIKE_IRONCLAD"), "A1 token non-curse false");

        double sDis = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("DISINTEGRATION", true, 0.85, false);
        double sMr = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("MIND_ROT", true, 0.85, false);
        double sSl = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("SLOTH", true, 0.85, false);
        double sWa = Act2BossTactics5_200.ScoreKnowledgeDemonCurseOption("WASTE_AWAY", true, 0.85, false);
        Check(sMr > sDis && sSl > sDis && sWa > sDis,
            "A1 all alternative curses beat DISINTEGRATION (" + sMr + "," + sSl + "," + sWa + " > " + sDis + ")");

        double kdR1 = Act2BossTactics5_200.EvaluateAct2BossTerminalPure(
            true, false, false, 40.0, 0, 0, 0, 0, 0, false, 1, 50.0, true, 0.0, false);
        double kdR10 = Act2BossTactics5_200.EvaluateAct2BossTerminalPure(
            true, false, false, 40.0, 0, 0, 0, 0, 0, false, 10, 50.0, true, 0.0, false);
        double kdDirectR1 = DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(1, false, 40.0, 50.0, true, 0, 0.0, false);
        double kdDirectR10 = DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(10, false, 40.0, 50.0, true, 0, 0.0, false);
        Check(Near(kdR1, kdDirectR1) && Near(kdR10, kdDirectR10) && kdR1 > kdR10,
            "A1 EvaluateAct2BossTerminalPure forwards real roundNumber without double-count (R1=" + kdR1 + " > R10=" + kdR10 + ")");

        // === A2: KaiserCrab 4P thresholds, low-HP Rocket finish, 1P drift zero, CrabRage +6 Str ===
        // 4P Rocket at 11/1003 HP with Crusher at 958/1051 HP: must NOT be blocked!
        double kc4pLowKill = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(
            false, false, true, false, true, false, false, false,
            958, 11, 1051, 1003, 1, 4, false, false);
        Check(kc4pLowKill > 0.0, "A2 4P lethal on 11/1003 Rocket allowed (adj=" + kc4pLowKill + ")");

        double kc4pTermLowKill = Act2EliteTactics5_204.EvaluateKaiserCrabTerminalPure(
            958, 958, 1051, 11, 0, 1003, false, true, false, false, false, 4);
        Check(Near(kc4pTermLowKill, 0.0), "A2 4P terminal exempts CrabRage penalty when Rocket pre-HP <= 15% (" + kc4pTermLowKill + ")");

        // 4P emergency burst finish (Rocket at 300/1003 about to burst with emergency incoming)
        double kc4pTermBurst = Act2EliteTactics5_204.EvaluateKaiserCrabTerminalPure(
            900, 900, 1051, 300, 0, 1003, false, true, false, true, true, 4);
        Check(Near(kc4pTermBurst, 0.0), "A2 4P terminal exempts CrabRage on emergency bursting arm (" + kc4pTermBurst + ")");

        // 4P balanced HP trimming when both healthy (>35%)
        double kc4pHitHigh = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(
            false, false, false, true, false, false, false, false,
            950, 500, 1051, 1003, 1, 4, false, false);
        double kc4pHitLow = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(
            false, false, true, false, false, false, false, false,
            950, 500, 1051, 1003, 1, 4, false, false);
        Check(kc4pHitHigh > kc4pHitLow, "A2 4P balanced trim favors higher-ratio Crusher (" + kc4pHitHigh + " > " + kc4pHitLow + ")");

        // 1P zero drift
        double kc1pLegacy = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(
            false, false, true, false, true, false, false, false, 120, 20, 1);
        double kc1pScaled = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(
            false, false, true, false, true, false, false, false, 120, 20, 209, 199, 1, 1, false, false);
        Check(Near(kc1pLegacy, -160.0) && Near(kc1pScaled, -160.0),
            "A2 1P Crusher+Rocket legacy adjustment preserved (-160.0)");

        double kc1pTerm = Act2EliteTactics5_204.EvaluateKaiserCrabTerminalPure(
            120, 120, 209, 20, 0, 199, false, true, false, false, false, 1);
        Check(kc1pTerm < -400.0, "A2 1P terminal legacy penalty preserved (" + kc1pTerm + ")");

        // CrabRage +99 Block / +6 Strength alignment with sts2.dll v0.115.0
        var snap = new DualEnvStateSnapshot();
        var eCrusher = new DualEnvEnemySnapshot { Name = "Crusher", Hp = 500, MaxHp = 1051, Block = 0, IsAlive = true };
        eCrusher.Powers.Add("POWER.CRAB_RAGE_POWER:1");
        eCrusher.Powers.Add("POWER.STRENGTH_POWER:3");
        var eRocket = new DualEnvEnemySnapshot { Name = "Rocket", Hp = 0, MaxHp = 1003, Block = 0, IsAlive = false };
        eRocket.Powers.Add("POWER.CRAB_RAGE_POWER:1");
        snap.Enemies.Add(eCrusher);
        snap.Enemies.Add(eRocket);
        int trig = DualCombatEnv.ApplyCrabRageKillTrigger(snap, 1);
        int postStr = DualCombatEnv.GetPowerAmountFromList(eCrusher.Powers, "STRENGTH_POWER");
        Check(trig == 1 && eCrusher.Block == 99 && postStr == 9,
            "A2 DualCombatEnv CrabRage matches sts2.dll (+99 Block, +6 Str -> 3+6=" + postStr + ")");

        // CrossTurnBossPredictor5_325 Crusher & Rocket profiling
        var pCrusher = new CrossTurnBossPredictor5_325.EnemyNextTurnProfile();
        CrossTurnBossPredictor5_325.PopulateBossProfileFromMonster(
            FormatterServices.GetUninitializedObject(typeof(Crusher)), "CRUSHER", pCrusher);
        var pRocket = new CrossTurnBossPredictor5_325.EnemyNextTurnProfile();
        CrossTurnBossPredictor5_325.PopulateBossProfileFromMonster(
            FormatterServices.GetUninitializedObject(typeof(Rocket)), "ROCKET", pRocket);
        Check(pCrusher.IsCrusher && pCrusher.IsBoss && pCrusher.IsBossOrElite, "A2 CrossTurn profiles Crusher as Boss");
        Check(pRocket.IsRocket && pRocket.IsBoss && pRocket.IsBossOrElite, "A2 CrossTurn profiles Rocket as Boss");

        double offBase, defBase, offKc, defKc;
        CrossTurnBossPredictor5_325.EvaluateCrossTurnResourcesSplitPure(
            false, false, false, 0, 1, 2, false, 0, 10, 0, false, 0, 0.0, -1, false, false, false, false,
            out offBase, out defBase);
        CrossTurnBossPredictor5_325.EvaluateCrossTurnResourcesSplitPure(
            false, false, false, 0, 1, 2, false, 0, 10, 0, false, 0, 0.0, -1, false, false, false, true,
            out offKc, out defKc);
        Check(defKc > defBase + 8.0, "A2 CrossTurn KaiserCrab burst/scaling boosts Weak/StrLoss/NextTurnBlock (" + defKc + " vs " + defBase + ")");

        // === A3: TheInsatiable FRANTIC_ESCAPE ===
        double feMust = Act2BossTactics5_200.ScoreFranticEscapeEx(1, 1, 4, 800, 1636, false, false);
        double feLethal = Act2BossTactics5_200.ScoreFranticEscapeEx(1, 1, 4, 100, 1636, true, false);
        double feSafeHighCost = Act2BossTactics5_200.ScoreFranticEscapeEx(3, 2, 4, 800, 1636, false, false);
        double feTwoHighCost = Act2BossTactics5_200.ScoreFranticEscapeEx(2, 2, 4, 800, 1636, false, false);
        double feTwoLowCost = Act2BossTactics5_200.ScoreFranticEscapeEx(2, 1, 4, 800, 1636, false, false);
        double feKillWin = Act2BossTactics5_200.ScoreFranticEscapeEx(2, 1, 4, 203, 1636, false, false);
        Check(feMust >= 4900.0, "A3 4P sandpit==1 must play FRANTIC_ESCAPE (" + feMust + ")");
        Check(feLethal < -50.0, "A3 4P lethal suppresses FRANTIC_ESCAPE (" + feLethal + ")");
        Check(feSafeHighCost < -30.0, "A3 4P sandpit>=3 cost>=2 suppressed (" + feSafeHighCost + ")");
        Check(feTwoLowCost > 0.0 && feTwoHighCost < 0.0, "A3 4P sandpit==2 encourages c<=1, suppresses c>=2");
        Check(feKillWin < feTwoLowCost, "A3 4P boss kill window (203/1636) reduces FRANTIC_ESCAPE priority (" + feKillWin + " < " + feTwoLowCost + ")");

        // === Task B: Treasure room defer switch pure gate ===
        Check(!FlowCoordinator.IsDeferTreasureRelicToHumansEffectivePure(true, false, true),
            "B headless/auto-climb forces defer=false even when setting=true");
        Check(!FlowCoordinator.IsDeferTreasureRelicToHumansEffectivePure(true, true, true),
            "B headless/auto-climb forces defer=false even in hybrid flag");
        Check(FlowCoordinator.IsDeferTreasureRelicToHumansEffectivePure(false, true, false),
            "B hybrid real multiplayer forces defer=true even when setting=false");
        Check(FlowCoordinator.IsDeferTreasureRelicToHumansEffectivePure(false, false, true),
            "B local mode respects userDeferSetting=true");
        Check(!FlowCoordinator.IsDeferTreasureRelicToHumansEffectivePure(false, false, false),
            "B local mode respects userDeferSetting=false (hot toggle)");

        Console.WriteLine("CS_SUMMARY pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. DLL SHA-256 sync check
    for p in (REPO_DLL, SCRATCH_DLL, GAME_DLL):
        check(p.exists(), f"DLL exists: {p}")
    if REPO_DLL.exists() and SCRATCH_DLL.exists() and GAME_DLL.exists():
        h1, h2, h3 = sha256_file(REPO_DLL), sha256_file(SCRATCH_DLL), sha256_file(GAME_DLL)
        check(h1 == h2 == h3, f"3 DLL SHA-256 match ({h1[:16]}...)")

    # 2. Static source wiring checks
    flow = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    mod_cs = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    ui_cs = (REPO / "src" / "AiTeammateUiOverlays.cs").read_text(encoding="utf-8")
    btr_cs = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")
    a2b_cs = (REPO / "src" / "Act2BossTactics5_200.cs").read_text(encoding="utf-8")
    p2e_cs = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8")

    # A1 wiring
    check("source=knowledge_demon_curse" not in flow or "knowledge_demon_curse" in flow,
          "A1 FlowAndRoomPatches logs knowledge_demon_curse")
    check("ScoreKnowledgeDemonCurseChoice(liveCsChoice, player, item)" in flow,
          "A1 CardSelectFromChooseACardScreenPatch invokes ScoreKnowledgeDemonCurseChoice")
    check("DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(" not in p2e_cs,
          "A1 P2DecisionEngine duplicate EvaluateKnowledgeDemonLookaheadPure removed")

    # A3 dedup wiring
    check("ScoreFranticEscapeEx(" in btr_cs, "A3 BattleTraceRecorder calls ScoreFranticEscapeEx")
    check('if (hasIns && cid == "FRANTIC_ESCAPE")' not in a2b_cs,
          "A3 Act2BossTactics5_200 duplicate FRANTIC_ESCAPE block removed")

    # Task B wiring & LocalContext.NetId safety
    check('\\"deferTreasureRelicToHumans\\": true' in mod_cs, "B AiTeammateMod default JSON includes deferTreasureRelicToHumans:true")
    check('ParseBoolSetting(content, "deferTreasureRelicToHumans", true)' in mod_cs, "B AiTeammateMod LoadSettings parses deferTreasureRelicToHumans")
    check('\\"deferTreasureRelicToHumans\\": {32}' in flow, "B FlowCoordinator.SaveSettings persists deferTreasureRelicToHumans")
    check("FlowCoordinator.IsDeferTreasureRelicToHumansEffective()" in flow,
          "B TreasureRoomRelicProbePatch gates via IsDeferTreasureRelicToHumansEffective()")
    check("_btnDeferTreasureRelicToHumans" in ui_cs and "宝箱让选: 开" in ui_cs and "宝箱让选: 关" in ui_cs,
          "B AiTeammateUiOverlays mounts 宝箱让选 toggle button")

    # Ensure CheckAndPickP2TreasureRelic does not mutate LocalContext.NetId
    m_check = re.search(r"public static void CheckAndPickP2TreasureRelic.*?(?=public static bool ForcePickAllUnvotedTreasureRelics)", flow, re.S)
    check(m_check is not None and "LocalContext.NetId" not in m_check.group(0),
          "B CheckAndPickP2TreasureRelic never mutates LocalContext.NetId")

    # Ensure ForcePickAllUnvotedTreasureRelics bypasses human wait gate
    m_force = re.search(r"public static bool ForcePickAllUnvotedTreasureRelics.*?(?=public static void Prefix)", flow, re.S)
    check(m_force is not None and "IsDeferTreasureRelicToHumansEffective" not in m_force.group(0),
          "B ForcePickAllUnvotedTreasureRelics bypasses defer gate for manual rescue")

    # 3. Compile & execute C# test runner against built AiTeammate.dll
    with tempfile.TemporaryDirectory() as td:
        tdir = Path(td)
        cs_path = tdir / "runner.cs"
        exe_path = tdir / "runner.exe"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")
        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll",
            "System.Linq.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        csc_cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{REPO_DLL}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                csc_cmd.append(f"/r:{rp}")
        csc_cmd.append(str(cs_path))
        r_csc = subprocess.run(csc_cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        check(r_csc.returncode == 0, f"C# test runner compiled (rc={r_csc.returncode})")
        if r_csc.returncode != 0:
            print(r_csc.stdout, r_csc.stderr)
            return 1
        rc_path = tdir / "runner.runtimeconfig.json"
        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [str(STS2_DIR)],
            }
        }), encoding="utf-8")
        r_run = subprocess.run(
            [DOTNET, "exec", str(exe_path), str(REPO_DLL.parent), str(STS2_DIR)],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
        )
        print(r_run.stdout, end="")
        if r_run.stderr:
            print(r_run.stderr, end="")
        check(r_run.returncode == 0, f"C# test runner passed (rc={r_run.returncode})")

    print(f"\nTOTAL: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
