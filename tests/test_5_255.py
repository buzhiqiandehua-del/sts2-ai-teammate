#!/usr/bin/env python3
"""Directive #5.255 verification suite:
1. Multi-instance SandpitPower (`[1, 5]`) returns `1` (MIN) in both `DualCombatEnv.cs` and
   `LearnedValueStore.GetSandpitRemaining`, and actor-targeted match returns the actor's own countdown.
2. `Act2BossTactics5_200.ScoreFranticEscape(1, cost)` returns lethal-survival override (`> 4000`),
   and `ScoreFranticEscape(2, 1)` returns positive buffer priority (`> 20`).
3. `headless_climb_runner.py` snapshot listers (`list_act2_boss_snapshots`, `list_act3_snapshots`,
   `list_act1_boss_snapshots`, `list_act2_snapshots`) skip empty/invalid temporary subdirectories
   while returning valid snapshot directories.
"""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

if str(REPO / "scripts") not in sys.path:
    sys.path.insert(0, str(REPO / "scripts"))

import headless_climb_runner  # noqa: E402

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
using System.Reflection;
using System.Runtime.CompilerServices;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;

public static class Test5255Runner
{
    static int _pass = 0;
    static int _fail = 0;
    static Assembly _stsAsm;
    static readonly BindingFlags BF = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    private delegate void NoOpNativeDelegate();
    private static readonly NoOpNativeDelegate _keepAliveNoOp = new NoOpNativeDelegate(NoOpNative);
    private static void NoOpNative() { }

    private static void InstallTestGodotShim()
    {
        try
        {
            Assembly godotAsm = typeof(Godot.GodotObject).Assembly;
            Type nf = godotAsm.GetType("Godot.NativeInterop.NativeFuncs");
            if (nf == null) return;
            Type cb = nf.GetNestedType("UnmanagedCallbacks", BindingFlags.NonPublic | BindingFlags.Public);
            if (cb == null) return;
            int size = System.Runtime.InteropServices.Marshal.SizeOf(cb);
            IntPtr table = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
            IntPtr fnPtr = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_keepAliveNoOp);
            int slots = size / IntPtr.Size;
            for (int i = 0; i < slots; i++)
            {
                System.Runtime.InteropServices.Marshal.WriteIntPtr(table, i * IntPtr.Size, fnPtr);
            }
            MethodInfo mInit = nf.GetMethod("Initialize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (mInit != null) mInit.Invoke(null, new object[] { table, size });
        }
        catch { }
    }

    static Creature MakeEnemyWithPowers(string monsterId, int hp, int maxHp, List<PowerModel> powers)
    {
        Creature c = (Creature)RuntimeHelpers.GetUninitializedObject(typeof(Creature));
        typeof(Creature).GetField("_currentHp", BF).SetValue(c, hp);
        typeof(Creature).GetField("_maxHp", BF).SetValue(c, maxHp);
        typeof(Creature).GetField("_powers", BF).SetValue(c, powers ?? new List<PowerModel>());
        return c;
    }

    static Creature MakePlayerCreature(int hp, int maxHp)
    {
        Creature c = (Creature)RuntimeHelpers.GetUninitializedObject(typeof(Creature));
        typeof(Creature).GetField("_currentHp", BF).SetValue(c, hp);
        typeof(Creature).GetField("_maxHp", BF).SetValue(c, maxHp);
        typeof(Creature).GetField("_powers", BF).SetValue(c, new List<PowerModel>());
        return c;
    }

    static SandpitPower MakeSandpit(Creature owner, Creature target, int amount)
    {
        SandpitPower sp = (SandpitPower)RuntimeHelpers.GetUninitializedObject(typeof(SandpitPower));
        FieldInfo fMut = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BF);
        if (fMut != null) fMut.SetValue(sp, true);
        typeof(PowerModel).GetField("_owner", BF).SetValue(sp, owner);
        typeof(PowerModel).GetField("_amount", BF).SetValue(sp, amount);
        FieldInfo fTgt = typeof(PowerModel).GetField("_target", BF);
        if (fTgt != null) fTgt.SetValue(sp, target);
        PropertyInfo pTgt = typeof(PowerModel).GetProperty("Target", BF);
        if (pTgt != null && pTgt.CanWrite) pTgt.SetValue(sp, target, null);
        return sp;
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = System.IO.Path.Combine(searchDirs[i], dllName);
                if (System.IO.File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll();
    }

    sealed class StubSandpitBackend : IDualSimBackend
    {
        public int PlayerCount { get { return 2; } }
        public int RoundNumber { get { return 4; } }
        public bool IsCombatWin() { return false; }
        public bool IsCombatDefeat() { return false; }
        public bool IsPlayerAlive(int actor) { return true; }
        public bool HasPredictionRisk() { return false; }
        public IDualSimBackend Fork() { return this; }
        public List<DualEnvLegalAction> GetLegalActions(int actor) { return new List<DualEnvLegalAction>(); }
        public bool TryPlayCard(int actor, int handIndex, int targetEnemyIndex, out string error) { error = null; return false; }
        public bool TryUsePotion(int actor, int potionSlot, int targetEnemyIndex, out string error) { error = null; return false; }
        public void FinishAllPlayersTurnAndRollover(out string error) { error = null; }
        public DualEnvStateSnapshot CaptureSnapshot(int roundNumber, int activeActor, bool[] playerEndedTurn, string terminalStatus, int stepCount)
        {
            var snap = new DualEnvStateSnapshot { RoundNumber = roundNumber, ActiveActor = activeActor, TerminalStatus = terminalStatus };
            snap.Players.Add(new DualEnvPlayerSnapshot { ActorIndex = 0, IsAlive = true, Hp = 60, MaxHp = 80, Block = 85 });
            snap.Players.Add(new DualEnvPlayerSnapshot { ActorIndex = 1, IsAlive = true, Hp = 60, MaxHp = 80, Block = 10 });
            snap.Enemies.Add(new DualEnvEnemySnapshot {
                Index = 0, Id = "MONSTER.THE_INSATIABLE", IsAlive = true, Hp = 200, MaxHp = 321,
                Powers = new List<string> { "POWER.SANDPIT_POWER:5", "POWER.SANDPIT_POWER:1" }
            });
            return snap;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        InstallTestGodotShim();
        _stsAsm = typeof(CombatState).Assembly;

        // 1. GetSandpitRemaining with multi-instance SandpitPower ([1, 5])
        Creature p1Cr = MakePlayerCreature(60, 80);
        Creature p2Cr = MakePlayerCreature(60, 80);
        Creature boss = MakeEnemyWithPowers("THE_INSATIABLE", 200, 321, null);
        List<PowerModel> bossPowers = new List<PowerModel> {
            MakeSandpit(boss, p1Cr, 1),
            MakeSandpit(boss, p2Cr, 5)
        };
        typeof(Creature).GetField("_powers", BF).SetValue(boss, bossPowers);

        CombatState cs = (CombatState)RuntimeHelpers.GetUninitializedObject(typeof(CombatState));
        typeof(CombatState).GetField("_enemies", BF).SetValue(cs, new List<Creature> { boss });

        int minRem = LearnedValueStore.GetSandpitRemaining(cs, null);
        int p1Rem = LearnedValueStore.GetSandpitRemaining(cs, null, p1Cr);
        int p2Rem = LearnedValueStore.GetSandpitRemaining(cs, null, p2Cr);
        Check(minRem == 1, "GetSandpitRemaining(cs, null) returns MIN positive 1 across [1, 5] (got " + minRem + ")");
        Check(p1Rem == 1 && p2Rem == 5, "Actor-targeted GetSandpitRemaining returns P1=1, P2=5 (got p1=" + p1Rem + ", p2=" + p2Rem + ")");

        // Reverse order [5, 1] without target match -> still returns MIN 1
        List<PowerModel> revPowers = new List<PowerModel> {
            MakeSandpit(boss, null, 5),
            MakeSandpit(boss, null, 1)
        };
        typeof(Creature).GetField("_powers", BF).SetValue(boss, revPowers);
        int revMin = LearnedValueStore.GetSandpitRemaining(cs, null, p1Cr);
        Check(revMin == 1, "GetSandpitRemaining returns MIN positive 1 on untargeted [5, 1] (got " + revMin + ")");

        // 2. DualCombatEnv multi-instance SandpitPower ([5, 1] -> MIN 1 triggers lethal -15000 lookahead)
        var envMin = new DualCombatEnv(new StubSandpitBackend(), 50);
        double rolloutMulti = envMin.EvaluateRolloutStateHeuristic(0);
        double sand1 = DualCombatEnv.EvaluateInsatiableLookaheadPure(1, false, 0.0);
        double sand5 = DualCombatEnv.EvaluateInsatiableLookaheadPure(5, false, 0.0);
        Check(rolloutMulti < -14000.0 && sand1 < -14000.0 && sand5 >= 0.0,
            "DualCombatEnv EvaluateRolloutStateHeuristic on [5, 1] uses MIN 1 -> lethal (" + rolloutMulti + ")");

        // Check DualCombatEnv.cs source uses min-positive (verified cleanly in Python too)
        // 3. ScoreFranticEscape lethal survival override
        double esc1c0 = Act2BossTactics5_200.ScoreFranticEscape(1, 0);
        double esc1c1 = Act2BossTactics5_200.ScoreFranticEscape(1, 1);
        double esc2c1 = Act2BossTactics5_200.ScoreFranticEscape(2, 1);
        Check(esc1c0 > 4000.0 && esc1c1 > 4000.0 && esc1c0 > esc1c1,
            "ScoreFranticEscape(1, cost) gives lethal survival override >4000 (c0=" + esc1c0 + ", c1=" + esc1c1 + ")");
        Check(esc2c1 > 20.0 && esc2c1 < 100.0,
            "ScoreFranticEscape(2, 1) gives proactive buffer bonus (" + esc2c1 + ")");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_harness() -> int:
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5255Runner.cs"
    exe_path = scratch_bin / "Test5255Runner.exe"
    rc_path = scratch_bin / "Test5255Runner.runtimeconfig.json"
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


def check_snapshot_empty_dir_guard() -> None:
    with tempfile.TemporaryDirectory() as td:
        root = Path(td)
        # Empty subdir
        (root / "snap-empty").mkdir()
        # Zero-byte file subdir
        (root / "snap-zerobyte").mkdir()
        (root / "snap-zerobyte" / "current_run_mp.save").write_text("", encoding="utf-8")
        # Valid Act 1, Act 2, Act 3 subdirs
        (root / "snap-act1").mkdir()
        (root / "snap-act1" / "current_run_mp.save").write_text(json.dumps({"current_act_index": 0}), encoding="utf-8")
        (root / "snap-act2").mkdir()
        (root / "snap-act2" / "current_run_mp.save").write_text(json.dumps({"current_act_index": 1}), encoding="utf-8")
        (root / "snap-act3").mkdir()
        (root / "snap-act3" / "current_run_mp.save").write_text(json.dumps({"current_act_index": 2}), encoding="utf-8")

        a1 = headless_climb_runner.list_act1_boss_snapshots(str(root))
        a2b = headless_climb_runner.list_act2_boss_snapshots(str(root))
        a2 = headless_climb_runner.list_act2_snapshots(str(root))
        a3 = headless_climb_runner.list_act3_snapshots(str(root))

        check(len(a1) == 1 and a1[0].endswith("snap-act1"), f"list_act1_boss_snapshots skips empty/0B dirs (got {a1})")
        check(len(a2b) == 1 and a2b[0].endswith("snap-act2"), f"list_act2_boss_snapshots skips empty/0B dirs (got {a2b})")
        check(len(a2) == 2 and all("snap-empty" not in x and "snap-zerobyte" not in x for x in a2),
              f"list_act2_snapshots skips empty/0B dirs (got {a2})")
        check(len(a3) == 1 and a3[0].endswith("snap-act3"), f"list_act3_snapshots skips empty/0B dirs (got {a3})")


def check_dualcombatenv_min_sandpit_source() -> None:
    dce = (REPO / "src" / "DualCombatEnv.cs").read_text(encoding="utf-8", errors="replace")
    check("val > 0 && (sandpit == 0 || val < sandpit)" in dce and "val > sandpit" not in dce,
          "DualCombatEnv.cs uses min-positive aggregation for SANDPIT (no val > sandpit)")


def main() -> int:
    global _pass, _fail
    _pass = 0
    _fail = 0
    check_dualcombatenv_min_sandpit_source()
    check_snapshot_empty_dir_guard()
    rc = run_cs_harness()
    check(rc == 0, f"C# Test5255Runner exited rc={rc}")
    print(f"\n[test_5_255] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
