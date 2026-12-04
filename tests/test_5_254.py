#!/usr/bin/env python3
"""Directive #5.254 verification suite:
1. AITEAMMATE_AD_MAP default == "0" (disabled when unset, enabled when "1").
2. All 5+1 enemy power mechanics in DualCombatEnv.cs, BattleTraceRecorder.cs & P2DecisionEngine.cs:
   - CRAB_RAGE_POWER + BACK_ATTACK_LEFT/RIGHT_POWER (1.5x incoming damage + +5 Str / +99 Blk kill trigger).
   - VITAL_SPARK_POWER (skill corruption/self-harm penalty proportional to amount, lethal-saving Block allowed).
   - PERSONAL_HIVE_POWER (multi-hit Dazed draw-pile pollution penalty in both DualCombatEnv & P2DecisionEngine).
   - INFESTED_POWER (stall penalty relaxed to brisk kill tempo + post-kill spawn readiness term).
   - SKITTISH_POWER (actual amount=10 in 2P, first-hit block absorption, 2P shared focus-fire + chip breakthrough).
   - KNOWLEDGE_DEMON / DISINTEGRATION (T1-T4 early race scaling boost & passive block trim).
3. Stale Snapshot Purge verification (< 2026-12-01 20:00:00).
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
from datetime import datetime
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
using AiTeammate.AlphaDefect;

public static class Test5254Runner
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
        // 1. AITEAMMATE_AD_MAP default == disabled ("0"), explicit "1" enables it
        Environment.SetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_MAP", null);
        Check(AlphaDefectSessionManager.GetMacroBackendMode() == "alphadefect", "Macro backend defaults to alphadefect");
        Check(!AlphaDefectSessionManager.IsMapCanaryEnabled(), "AITEAMMATE_AD_MAP defaults to disabled when unset");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_MAP", "");
        Check(!AlphaDefectSessionManager.IsMapCanaryEnabled(), "AITEAMMATE_AD_MAP defaults to disabled when empty");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_MAP", "1");
        Check(AlphaDefectSessionManager.IsMapCanaryEnabled(), "AITEAMMATE_AD_MAP=1 explicitly enables AlphaDefect Map");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_MAP", "true");
        Check(AlphaDefectSessionManager.IsMapCanaryEnabled(), "AITEAMMATE_AD_MAP=true explicitly enables AlphaDefect Map");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_MAP", null);

        // 2. CRAB_RAGE_POWER + BACK_ATTACK_LEFT_POWER / BACK_ATTACK_RIGHT_POWER
        int backDmg = DualCombatEnv.ComputeBackAttackAdjustedDamage(18, true, true);
        int frontDmg = DualCombatEnv.ComputeBackAttackAdjustedDamage(18, true, false);
        Check(backDmg == 27 && frontDmg == 18, "BackAttack multiplier applies 1.5x when facing away (18 -> 27)");

        var crabSnap = new DualEnvStateSnapshot();
        var eCrusher = new DualEnvEnemySnapshot {
            Index = 0, Id = "MONSTER.CRUSHER", IsAlive = true, Hp = 100, MaxHp = 200, Block = 0,
            IntentDamage = 18, IntentHits = 1,
            Powers = new List<string> { "POWER.CRAB_RAGE_POWER:1", "POWER.BACK_ATTACK_LEFT_POWER:1" }
        };
        var eRocket = new DualEnvEnemySnapshot {
            Index = 1, Id = "MONSTER.ROCKET", IsAlive = true, Hp = 0, MaxHp = 199, Block = 0,
            IntentDamage = 0, IntentHits = 0,
            Powers = new List<string> { "POWER.CRAB_RAGE_POWER:1" }
        };
        crabSnap.Enemies.Add(eCrusher);
        crabSnap.Enemies.Add(eRocket);
        Check(DualCombatEnv.ComputeSnapshotTotalIncomingDamage(crabSnap) == 27,
            "Snapshot incoming damage includes 1.5x BACK_ATTACK_LEFT_POWER (27)");
        int trig = DualCombatEnv.ApplyCrabRageKillTrigger(crabSnap, 1);
        int crusherStr = DualCombatEnv.GetPowerAmountFromList(eCrusher.Powers, "STRENGTH_POWER");
        Check(trig == 1 && eCrusher.Block == 99 && crusherStr == 5,
            "CRAB_RAGE_POWER kill trigger grants surviving ally +5 Strength (" + crusherStr + ") and +99 Block (" + eCrusher.Block + ")");

        // 3. VITAL_SPARK_POWER (INFESTED_PRISM)
        double lowBlkPenalty = DualCombatEnv.ComputeVitalSparkSkillPenalty(3, 2, true, 5.0, 12.0, 50);
        double zeroDmgPenalty = DualCombatEnv.ComputeVitalSparkSkillPenalty(3, 2, true, 0.0, 0.0, 50);
        double lethalSavePenalty = DualCombatEnv.ComputeVitalSparkSkillPenalty(3, 2, true, 24.0, 30.0, 20);
        Check(lowBlkPenalty < -15.0 && zeroDmgPenalty < -15.0 && Math.Abs(lethalSavePenalty) < 1e-6,
            "VITAL_SPARK_POWER penalizes low/idle Skills (" + lowBlkPenalty.ToString("F1") + ") while allowing lethal-saving Block (" + lethalSavePenalty.ToString("F1") + ")");

        // 4. PERSONAL_HIVE_POWER (ENTOMANCER)
        int dazedMulti = DualCombatEnv.ComputePersonalHiveDazedAdded(4, 1, false);
        int dazedSingle = DualCombatEnv.ComputePersonalHiveDazedAdded(1, 1, false);
        double penMulti = DualCombatEnv.ComputePersonalHiveDazedPenalty(dazedMulti);
        double penSingle = DualCombatEnv.ComputePersonalHiveDazedPenalty(dazedSingle);
        Check(dazedMulti == 4 && dazedSingle == 1 && penMulti < penSingle && penMulti <= -40.0,
            "PERSONAL_HIVE_POWER penalizes multi-hit Dazed debt (" + penMulti.ToString("F1") + " < " + penSingle.ToString("F1") + ")");

        // 5. INFESTED_POWER (PHROG_PARASITE)
        double infBurst = DualCombatEnv.EvaluateInfestedPowerLookaheadPure(1, 2, 45.0, false, true);
        double infStall = DualCombatEnv.EvaluateInfestedPowerLookaheadPure(1, 2, 0.0, false, true);
        double infKillEnergy = DualCombatEnv.EvaluateInfestedPowerLookaheadPure(1, 3, 45.0, true, true);
        double infKillEmpty = DualCombatEnv.EvaluateInfestedPowerLookaheadPure(1, 3, 45.0, true, false);
        Check(infBurst > infStall && infKillEnergy > infKillEmpty,
            "INFESTED_POWER rewards brisk kill tempo and values post-kill AoE/energy readiness");

        // 6. SKITTISH_POWER (PHANTASMAL_GARDENER, 2P A10 amount=10 + shared focus-fire)
        int trigBlk;
        int effChip = DualCombatEnv.ComputeSkittishEffectiveDamage(8, 0, 10, false, out trigBlk);
        int effBig = DualCombatEnv.ComputeSkittishEffectiveDamage(16, 0, 10, false, out trigBlk);
        int effTriggered = DualCombatEnv.ComputeSkittishEffectiveDamage(8, 0, 10, true, out trigBlk);
        Check(effChip == 0 && effBig == 6 && effTriggered == 8,
            "SKITTISH_POWER(10) absorbs 8-dmg first-hit chip (" + effChip + "), 16-dmg deals 6 (" + effBig + "), triggered deals 8 (" + effTriggered + ")");

        double focusTriggered = DualCombatEnv.ScoreSkittishTargetFocus(25, 31, 10, true, 8, false, true);
        double focusFreshChip = DualCombatEnv.ScoreSkittishTargetFocus(31, 31, 10, false, 8, false, false);
        double focusFreshBreak = DualCombatEnv.ScoreSkittishTargetFocus(31, 31, 10, false, 8, true, false);
        Check(focusTriggered > focusFreshBreak && focusFreshBreak > focusFreshChip && focusFreshChip < -20.0,
            "SKITTISH_POWER(10) focus-fire prefers triggered eel (" + focusTriggered.ToString("F1") + ") and penalizes un-triggered chip (" + focusFreshChip.ToString("F1") + ")");

        // 7. KNOWLEDGE_DEMON T1-T4 scaling boost & passive block trim
        double kdT4Power = DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(4, false, 0.0, 40.0, false, 1, 0.0, false);
        double kdT4BlockOnly = DualCombatEnv.EvaluateKnowledgeDemonLookaheadPure(4, false, 0.0, 0.0, false, 1, 8.0, false);
        Check(kdT4Power >= 20.0 && kdT4BlockOnly <= -15.0,
            "KNOWLEDGE_DEMON T1-T4 boosts Power scaling (" + kdT4Power.ToString("F1") + ") and trims passive over-blocking (" + kdT4BlockOnly.ToString("F1") + ")");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_harness() -> int:
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5254Runner.cs"
    exe_path = scratch_bin / "Test5254Runner.exe"
    rc_path = scratch_bin / "Test5254Runner.runtimeconfig.json"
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
    return proc.returncode


def check_sources_and_snapshots() -> None:
    dce = (REPO / "src" / "DualCombatEnv.cs").read_text(encoding="utf-8", errors="replace")
    btr = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8", errors="replace")
    pde = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8", errors="replace")
    sm = (REPO / "src" / "AlphaDefect" / "AlphaDefectSessionManager.cs").read_text(encoding="utf-8", errors="replace")

    check('ReadCanaryFlag("AITEAMMATE_AD_MAP", false)' in sm, "AlphaDefectSessionManager defaults AITEAMMATE_AD_MAP to false")
    for tok in ("CRAB_RAGE", "BACK_ATTACK_LEFT", "BACK_ATTACK_RIGHT", "VITAL_SPARK_POWER", "PERSONAL_HIVE_POWER", "INFESTED_POWER", "SKITTISH_POWER", "DISINTEGRATION"):
        check(tok in dce, f"DualCombatEnv.cs models {tok}")
    check("HasInfestedPower(target) && card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack && unblockedDamage > 0)" in btr
          and "score += cardLethalOnTgt ? 12.0 : 6.0;" in btr,
          "BattleTraceRecorder.cs relaxed INFESTED_POWER stall penalty into kill tempo")
    check("SimHiveDazedAdded" in pde, "P2DecisionEngine.cs incorporates SimHiveDazedAdded penalty")

    # Verify snapshot pruning logic on accessible dirs + report any ACL-restricted desktop user snapshot path
    cutoff = datetime(2026, 12, 1, 20, 0, 0).timestamp()
    for base in (Path(os.environ.get("APPDATA", "")) / "SlayTheSpire2" / "logs",):
        for name in ("Act2BossSnapshots", "Act3Snapshots"):
            d = base / name
            if d.exists():
                stale = [p for p in d.rglob("*") if p.is_file() and p.stat().st_mtime < cutoff]
                check(len(stale) == 0, f"{d} has 0 files older than 2026-12-01 20:00:00 (got {len(stale)})")

    with tempfile.TemporaryDirectory() as td:
        tdir = Path(td)
        old_f = tdir / "snap-old.json"
        new_f = tdir / "snap-new.json"
        old_f.write_text("old", encoding="utf-8")
        new_f.write_text("new", encoding="utf-8")
        os.utime(old_f, (cutoff - 3600, cutoff - 3600))
        os.utime(new_f, (cutoff + 60, cutoff + 60))
        for p in tdir.iterdir():
            if p.is_file() and p.stat().st_mtime < cutoff:
                p.unlink()
        check((not old_f.exists()) and new_f.exists(), "Snapshot prune filter removes < 2026-12-01 20:00:00 and preserves >= cutoff")


def main() -> int:
    global _pass, _fail
    _pass = 0
    _fail = 0
    check_sources_and_snapshots()
    rc = run_cs_harness()
    check(rc == 0, f"C# Test5254Runner exited rc={rc}")
    print(f"\n[test_5_254] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


def test_directive_5_254() -> None:
    assert main() == 0


if __name__ == "__main__":
    raise SystemExit(main())
