#!/usr/bin/env python3
"""Directive #5.256 verification suite:
Act 3 Top-3 Boss Mechanics in DualCombatEnv.cs:
1. TEST_SUBJECT:
   - ADAPTABLE_POWER prevents false +5000 Victory on P1/P2 kill (scores phase progress +220 instead).
   - ComputeEnrageSkillPenalty penalizes non-lethal Skill while allowing lethal-saving Block.
   - ComputePainfulStabsBlockBonus rewards full block vs unblocked penetration.
2. AEONGLASS:
   - EvaluateAeonglassDoomLookaheadPure triggers lethal urgency (< -10000) when DOOM_POWER >= playerHp,
     and boosts DPS race as Doom climbs / late rounds.
   - ComputeWitheringPlayPenalty penalizes low-value filler card spam.
3. QUEEN + TORCH_HEAD_AMALGAM:
   - ComputeQueenFocusWeightedDamage & EvaluateRolloutStateHeuristicSnapshot:
     1.4x Queen body damage strongly beats 0.25x non-lethal minion chip damage; 0.75x when minion killed.
4. Zero side effects when none of these powers/bosses are present.
"""

from __future__ import annotations

import json
import subprocess
import sys
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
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


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using AiTeammate;

public static class Test5256Runner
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
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = System.IO.Path.Combine(searchDirs[i], dllName);
                if (System.IO.File.Exists(p)) return System.Reflection.Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // 1. TEST_SUBJECT: ADAPTABLE_POWER prevents false +5000 Victory on P1 kill
        var tsSnap = new DualEnvStateSnapshot { RoundNumber = 2, TerminalStatus = "Victory" };
        tsSnap.Enemies.Add(new DualEnvEnemySnapshot
        {
            Index = 0, Id = "MONSTER.TEST_SUBJECT", IsAlive = false, Hp = 0, MaxHp = 350,
            Powers = new List<string> { "POWER.ADAPTABLE_POWER:1" }
        });
        tsSnap.Players.Add(new DualEnvPlayerSnapshot { ActorIndex = 0, IsAlive = true, Hp = 60, MaxHp = 80, Block = 12 });
        double tsScore = DualCombatEnv.EvaluateRolloutStateHeuristicSnapshot(tsSnap, 0);
        Check(tsScore < 1000.0 && tsScore >= 500.0,
            "TEST_SUBJECT ADAPTABLE_POWER prevents +5000 Victory and scores phase progress (got " + tsScore.ToString("F1") + ")");

        // Normal Victory without ADAPTABLE_POWER still returns 5000.0
        var normWinSnap = new DualEnvStateSnapshot { RoundNumber = 2, TerminalStatus = "Victory" };
        normWinSnap.Enemies.Add(new DualEnvEnemySnapshot
        {
            Index = 0, Id = "MONSTER.GREMLIN_NOB", IsAlive = false, Hp = 0, MaxHp = 100,
            Powers = new List<string>()
        });
        double normWinScore = DualCombatEnv.EvaluateRolloutStateHeuristicSnapshot(normWinSnap, 0);
        Check(Math.Abs(normWinScore - 5000.0) < 0.01,
            "Normal Victory without ADAPTABLE_POWER still returns 5000.0 (got " + normWinScore.ToString("F1") + ")");

        // 2. TEST_SUBJECT: ENRAGE_POWER Skill penalty
        double enrSkillIdle = DualCombatEnv.ComputeEnrageSkillPenalty(2, true, 5.0, 0.0, 50);
        double enrSkillLethal = DualCombatEnv.ComputeEnrageSkillPenalty(2, true, 30.0, 30.0, 25);
        double enrAttack = DualCombatEnv.ComputeEnrageSkillPenalty(2, false, 0.0, 0.0, 50);
        Check(enrSkillIdle <= -30.0 && Math.Abs(enrSkillLethal) < 0.01 && Math.Abs(enrAttack) < 0.01,
            "ENRAGE_POWER penalizes non-lethal Skill (" + enrSkillIdle.ToString("F1") + "), allows lethal Block (0), ignores Attack (0)");

        // 3. TEST_SUBJECT: PAINFUL_STABS_POWER full-block bonus vs unblocked penetration
        double stabsFull = DualCombatEnv.ComputePainfulStabsBlockBonus(1, 24.0, 24.0);
        double stabsUnblk = DualCombatEnv.ComputePainfulStabsBlockBonus(1, 24.0, 10.0);
        double stabsZero = DualCombatEnv.ComputePainfulStabsBlockBonus(0, 24.0, 10.0);
        Check(stabsFull >= 28.0 && stabsUnblk < 0.0 && Math.Abs(stabsZero) < 0.01,
            "PAINFUL_STABS_POWER rewards full block (" + stabsFull.ToString("F1") + ") vs penetration (" + stabsUnblk.ToString("F1") + ")");

        // 4. AEONGLASS: DOOM_POWER lethal urgency & DPS race
        double doomLethal = DualCombatEnv.EvaluateAeonglassDoomLookaheadPure(65, 60, 200.0, 20.0, 8);
        double doomHigh = DualCombatEnv.EvaluateAeonglassDoomLookaheadPure(35, 60, 200.0, 0.0, 6);
        double doomLow = DualCombatEnv.EvaluateAeonglassDoomLookaheadPure(10, 60, 200.0, 0.0, 2);
        Check(doomLethal < -10000.0 && doomHigh > doomLow && doomHigh >= 140.0,
            "AEONGLASS DOOM_POWER lethal (" + doomLethal.ToString("F1") + ") and high-urgency DPS (" + doomHigh.ToString("F1") + " > " + doomLow.ToString("F1") + ")");

        // Snapshot check: AEONGLASS alive with DOOM_POWER >= playerHp returns < -10000
        var aeonSnap = new DualEnvStateSnapshot { RoundNumber = 9, TerminalStatus = "Ongoing" };
        aeonSnap.Enemies.Add(new DualEnvEnemySnapshot
        {
            Index = 0, Id = "MONSTER.AEONGLASS", IsAlive = true, Hp = 500, MaxHp = 1391,
            Powers = new List<string> { "POWER.WITHERING_PRESENCE_POWER:1" }
        });
        aeonSnap.Players.Add(new DualEnvPlayerSnapshot
        {
            ActorIndex = 0, IsAlive = true, Hp = 55, MaxHp = 80, Block = 10,
            Powers = new List<string> { "POWER.DOOM_POWER:60" }
        });
        double aeonScore = DualCombatEnv.EvaluateRolloutStateHeuristicSnapshot(aeonSnap, 0);
        Check(aeonScore < -10000.0,
            "AEONGLASS snapshot with DOOM >= HP triggers lethal urgency (" + aeonScore.ToString("F1") + ")");

        // 5. AEONGLASS: WITHERING_PRESENCE_POWER filler card spam penalty
        double withLow = DualCombatEnv.ComputeWitheringPlayPenalty(2, 3, 2.0);
        double withHigh = DualCombatEnv.ComputeWitheringPlayPenalty(2, 3, 25.0);
        double withNone = DualCombatEnv.ComputeWitheringPlayPenalty(0, 3, 2.0);
        Check(withLow <= -8.0 && withHigh > withLow && Math.Abs(withNone) < 0.01,
            "WITHERING_PRESENCE_POWER penalizes low-value filler (" + withLow.ToString("F1") + ") more than high-value (" + withHigh.ToString("F1") + ")");

        // 6. QUEEN + TORCH_HEAD_AMALGAM: 1.4x Queen body vs 0.25x non-lethal minion chip vs 0.75x minion kill
        double qDmg = DualCombatEnv.ComputeQueenFocusWeightedDamage(true, true, false, 100.0, false);
        double mChip = DualCombatEnv.ComputeQueenFocusWeightedDamage(true, false, true, 100.0, false);
        double mKill = DualCombatEnv.ComputeQueenFocusWeightedDamage(true, false, true, 100.0, true);
        Check(Math.Abs(qDmg - 140.0) < 0.01 && Math.Abs(mChip - 25.0) < 0.01 && Math.Abs(mKill - 75.0) < 0.01,
            "Queen focus weights: Queen=" + qDmg + ", MinionChip=" + mChip + ", MinionKill=" + mKill);

        var qSnapQueenHit = new DualEnvStateSnapshot { RoundNumber = 2, TerminalStatus = "Ongoing" };
        qSnapQueenHit.Enemies.Add(new DualEnvEnemySnapshot { Index = 0, Id = "MONSTER.QUEEN", IsAlive = true, Hp = 889, MaxHp = 1089, Powers = new List<string>() });
        qSnapQueenHit.Enemies.Add(new DualEnvEnemySnapshot { Index = 1, Id = "MONSTER.TORCH_HEAD_AMALGAM", IsAlive = true, Hp = 548, MaxHp = 548, Powers = new List<string> { "POWER.MINION_POWER:1" } });
        qSnapQueenHit.Players.Add(new DualEnvPlayerSnapshot { ActorIndex = 0, IsAlive = true, Hp = 70, MaxHp = 80 });

        var qSnapMinionHit = new DualEnvStateSnapshot { RoundNumber = 2, TerminalStatus = "Ongoing" };
        qSnapMinionHit.Enemies.Add(new DualEnvEnemySnapshot { Index = 0, Id = "MONSTER.QUEEN", IsAlive = true, Hp = 1089, MaxHp = 1089, Powers = new List<string>() });
        qSnapMinionHit.Enemies.Add(new DualEnvEnemySnapshot { Index = 1, Id = "MONSTER.TORCH_HEAD_AMALGAM", IsAlive = true, Hp = 348, MaxHp = 548, Powers = new List<string> { "POWER.MINION_POWER:1" } });
        qSnapMinionHit.Players.Add(new DualEnvPlayerSnapshot { ActorIndex = 0, IsAlive = true, Hp = 70, MaxHp = 80 });

        double qScoreBody = DualCombatEnv.EvaluateRolloutStateHeuristicSnapshot(qSnapQueenHit, 0);
        double qScoreMinion = DualCombatEnv.EvaluateRolloutStateHeuristicSnapshot(qSnapMinionHit, 0);
        Check(qScoreBody > qScoreMinion * 4.0 && Math.Abs(qScoreBody - 280.0) < 0.01 && Math.Abs(qScoreMinion - 50.0) < 0.01,
            "200 dmg on QUEEN (" + qScoreBody.ToString("F1") + ") strongly beats 200 chip on TORCH_HEAD_AMALGAM (" + qScoreMinion.ToString("F1") + ")");

        // 7. Zero side effects on unrelated Act 1 fight
        var unrelatedSnap = new DualEnvStateSnapshot { RoundNumber = 3, TerminalStatus = "Ongoing" };
        unrelatedSnap.Enemies.Add(new DualEnvEnemySnapshot { Index = 0, Id = "MONSTER.JAW_WORM", IsAlive = true, Hp = 30, MaxHp = 44, Powers = new List<string>() });
        unrelatedSnap.Players.Add(new DualEnvPlayerSnapshot { ActorIndex = 0, IsAlive = true, Hp = 60, MaxHp = 80, Block = 5 });
        double unrelatedScore = DualCombatEnv.EvaluateRolloutStateHeuristicSnapshot(unrelatedSnap, 0);
        Check(Math.Abs(unrelatedScore - 14.0) < 0.01,
            "Unrelated Act 1 fight has exact baseline score 14.0 (got " + unrelatedScore.ToString("F1") + ")");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5256Runner.cs"
    exe_path = scratch_bin / "Test5256Runner.exe"
    rc_path = scratch_bin / "Test5256Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.ComponentModel.Primitives.dll", "System.Console.dll",
            "System.Diagnostics.Process.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{MOD_DIR / 'AiTeammate.dll'}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    proc = subprocess.run([DOTNET, "exec", str(exe_path)], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0, f"C# Test5256Runner exited rc={proc.returncode}")

    print(f"\n[test_5_256] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
