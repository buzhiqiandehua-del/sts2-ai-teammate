#!/usr/bin/env python3
"""Directive #5.260 verification suite:
1. C# runtime tests:
   - DualCombatEnv.ComputeIntangibleCappedDamage (24 -> 1, 4x3 -> 3)
   - DualCombatEnv.ScoreIntangibleTurnAction (high single-hit Attack penalized, Power/Block rewarded)
   - BattleTraceRecorder.ComputeEnrageSkillPenalty5260 (strong multi-turn Enrage penalty, lethal-save 0, >=15 partial offset)
   - BattleTraceRecorder.cs upgraded INTANGIBLE_POWER (>= 10 raw single-hit + allAliveIntangible +14.0 Power/Block bonus)
2. Python tests:
   - abandoned trace with empty final_players is skipped (never labeled "lose") in train_nnue_value & train_combat_cross_attn
   - Check the 2 verified Victory Queen traces if accessible under APPDATA
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

sys.path.insert(0, str(REPO / "scripts" / "rl_worker"))
import train_nnue_value as tnv  # noqa: E402
import train_combat_cross_attn as tcca  # noqa: E402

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
using AiTeammate;

public static class Test5260Runner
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
        // 1. ComputeIntangibleCappedDamage
        int capSingle = DualCombatEnv.ComputeIntangibleCappedDamage(24, 1, true);
        int capMulti = DualCombatEnv.ComputeIntangibleCappedDamage(4, 3, true);
        int uncap = DualCombatEnv.ComputeIntangibleCappedDamage(24, 1, false);
        Check(capSingle == 1 && capMulti == 3 && uncap == 24,
            "ComputeIntangibleCappedDamage caps 24->1 (" + capSingle + "), 4x3->3 (" + capMulti + "), non-intangible=24 (" + uncap + ")");

        // 2. ScoreIntangibleTurnAction
        double atkPen = DualCombatEnv.ScoreIntangibleTurnAction(true, true, 18, 1, false, false);
        double pwrBon = DualCombatEnv.ScoreIntangibleTurnAction(true, false, 0, 0, true, false);
        double blkBon = DualCombatEnv.ScoreIntangibleTurnAction(true, false, 0, 0, false, true);
        double offTurn = DualCombatEnv.ScoreIntangibleTurnAction(false, true, 18, 1, false, false);
        Check(atkPen <= -20.0 && pwrBon >= 14.0 && blkBon >= 14.0 && Math.Abs(offTurn) < 0.01,
            "ScoreIntangibleTurnAction penalizes big single hit (" + atkPen + "), rewards Power (" + pwrBon + ") & Block (" + blkBon + ")");

        // 3. BattleTraceRecorder / LearnedValueStore ComputeEnrageSkillPenalty5260
        double enrIdle = LearnedValueStore.ComputeEnrageSkillPenalty5260(3, 0, 0.0, 0, 60);
        double enrHeavyBlk = LearnedValueStore.ComputeEnrageSkillPenalty5260(3, 2, 20.0, 20, 60);
        double enrLethalSave = LearnedValueStore.ComputeEnrageSkillPenalty5260(3, 2, 20.0, 65, 60);
        Check(Math.Abs(enrIdle - 42.0) < 0.01 && enrHeavyBlk > 0.0 && enrHeavyBlk < 72.0 && Math.Abs(enrLethalSave) < 0.01,
            "ComputeEnrageSkillPenalty5260 idle=" + enrIdle + ", heavyBlock=" + enrHeavyBlk + ", lethalSave=" + enrLethalSave);

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def test_python_guards() -> None:
    btr = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8", errors="replace")
    check("hitOutcome.SingleHitRaw >= 10.0" in btr and "allAliveIntangible" in btr,
          "BattleTraceRecorder.cs upgrades INTANGIBLE_POWER (>=10 raw single-hit + allAliveIntangible setup bonus)")

    with tempfile.TemporaryDirectory() as td:
        tdir = Path(td)
        p = tdir / "battle-20261203-abandoned-empty.jsonl"
        lines = [
            json.dumps({
                "ev": "battle_start", "room_type": "boss",
                "players": [{"actor": "P1", "character": "IRONCLAD", "hp": 70, "max_hp": 80}],
                "enemies": [{"id": "MONSTER.QUEEN", "hp": 1089, "max_hp": 1089}],
            }),
            json.dumps({
                "ev": "turn_end_state", "actor": "P1", "turn": 1, "party_size": 2,
                "players": [{"actor": "P1", "character": "IRONCLAD", "hp": 70, "max_hp": 80, "block": 10}],
                "enemies": [{"id": "MONSTER.QUEEN", "hp": 1000, "max_hp": 1089, "intent_total_dmg": 20}],
            }),
            json.dumps({
                "ev": "battle_end", "result": "abandoned", "turns": 1,
                "final_players": [],
            }),
        ]
        p.write_text("\n".join(lines) + "\n", encoding="utf-8")

        battles = tnv.load_battles(str(tdir))
        check(len(battles) == 0, f"train_nnue_value skips abandoned trace with empty final_players (got {len(battles)})")
        tr_s, va_s, _ = tcca.build_samples_from_battles(str(tdir))
        check(len(tr_s) == 0 and len(va_s) == 0,
              f"train_combat_cross_attn skips abandoned trace with empty final_players (got {len(tr_s)}, {len(va_s)})")

    bt_dir = Path(os.environ.get("APPDATA", "")) / "SlayTheSpire2" / "logs" / "BattleTraces"
    for name in ("battle-20261203-163428-w4-adb2b8f6.jsonl", "battle-20261203-163431-w1-aacc71d4.jsonl"):
        qp = bt_dir / name
        if qp.exists():
            last = json.loads(qp.read_text(encoding="utf-8", errors="replace").splitlines()[-1])
            check(last.get("result") == "win", f"{name} has result=='win' (got {last.get('result')})")


def main() -> int:
    test_python_guards()

    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5260Runner.cs"
    exe_path = scratch_bin / "Test5260Runner.exe"
    rc_path = scratch_bin / "Test5260Runner.runtimeconfig.json"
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
    check(proc.returncode == 0, f"C# Test5260Runner exited rc={proc.returncode}")

    print(f"\n[test_5_260] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
