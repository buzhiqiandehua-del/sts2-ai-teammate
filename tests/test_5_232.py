#!/usr/bin/env python3
"""Directive #5.232 unit & wiring tests: Phase-Aware Cooperative Turn Scheduler."""

import json
import os
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"


def check_source_wiring():
    sched_cs = open(os.path.join(REPO, "src", "CoopPhaseScheduler5_232.cs"), "r", encoding="utf-8").read()
    for sym in (
        "TeamSetup", "CycleSetup", "DamageOrBlock", "DeferEndTurn", "LethalBypass",
        "MaxConsecutiveCyclePlays = 4", "SelectNextActorCore", "ShouldYieldPureAttackByPhase",
    ):
        assert sym in sched_cs, f"CoopPhaseScheduler5_232.cs missing {sym}"

    squad_cs = open(os.path.join(REPO, "src", "LocalSquadManager5_209.cs"), "r", encoding="utf-8").read()
    assert "CoopPhaseScheduler5_232.PickNextCombatBot" in squad_cs, "PickNextActiveCombatBot not wired to CoopPhaseScheduler5_232"
    assert "CoopPhaseScheduler5_232.ResetForNewRound" in squad_cs, "ResetCombatTurnPipelineForNewRound missing scheduler reset"

    host_cs = open(os.path.join(REPO, "src", "LocalDuoHost.cs"), "r", encoding="utf-8").read()
    for sym in (
        "CoopStateVersion", "BoardSignature", "InvalidateBotCombatPlans",
        "HoldKillEnabled", "p1HasKillReward", "wait_p1_vulnerable",
    ):
        assert sym in host_cs, f"LocalDuoHost.cs missing {sym}"

    build_ps1 = open(os.path.join(REPO, "build.ps1"), "r", encoding="utf-8").read()
    assert "CoopPhaseScheduler5_232.cs" in build_ps1, "build.ps1 missing CoopPhaseScheduler5_232.cs"
    print("[PASS] Source wiring & human-P1 preservation checks")


CS_TEST = r"""
using System;
using System.Collections.Generic;
using AiTeammate;

public static class Test5232Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static CoopPhaseScheduler5_232.ActorPhaseSnapshot MkActor(
        ulong id, bool alive = true, bool ready = false, bool lethal = false,
        bool setup = false, bool cycle = false, bool drawEnergy = false,
        bool drawHasSetup = false, bool nonAtk = false, bool anyPlay = true)
    {
        return new CoopPhaseScheduler5_232.ActorPhaseSnapshot
        {
            NetId = id,
            IsAlive = alive,
            IsReadyToEndTurn = ready,
            HasLethalClear = lethal,
            HasPlayableTeamSetup = setup,
            HasPlayableCycle = cycle,
            HasPlayableDrawOrEnergy = drawEnergy,
            DrawPileHasTeamSetup = drawHasSetup,
            HasPlayableNonAttackAction = nonAtk,
            HasAnyPlayableAction = anyPlay
        };
    }

    public static int Main(string[] args)
    {
        var cycleCounts = new Dictionary<ulong, int>();
        var defers = new Dictionary<ulong, int>();
        var deferStarts = new Dictionary<ulong, long>();

        // 1. Priority: TeamSetup > CycleSetup > DamageOrBlock > DeferEndTurn
        var actors1 = new List<CoopPhaseScheduler5_232.ActorPhaseSnapshot>
        {
            MkActor(2UL, anyPlay: true),
            MkActor(3UL, cycle: true, drawHasSetup: true, anyPlay: true),
            MkActor(4UL, setup: true, anyPlay: true)
        };
        var d1 = CoopPhaseScheduler5_232.SelectNextActorCore(actors1, null, false, 0UL, 0UL, cycleCounts, defers, deferStarts, 1000L);
        Check(d1.ChosenNetId == 4UL && d1.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.TeamSetup,
            "TeamSetup (P4) preempts DamageOrBlock (P2) and CycleSetup (P3)");

        // 2. No hand debuff, DrawPile has TeamSetup -> CycleSetup preempts pure damage
        var actors2 = new List<CoopPhaseScheduler5_232.ActorPhaseSnapshot>
        {
            MkActor(2UL, anyPlay: true),
            MkActor(3UL, cycle: true, drawEnergy: true, drawHasSetup: true, anyPlay: true)
        };
        var d2 = CoopPhaseScheduler5_232.SelectNextActorCore(actors2, null, true, 0UL, 0UL, cycleCounts, defers, deferStarts, 1000L);
        Check(d2.ChosenNetId == 3UL && d2.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup,
            "CycleSetup (P3 with DrawPile TeamSetup) preempts DamageOrBlock (P2)");

        // 3. 4-card CycleSetup budget cap: rotates to next CycleSetup AI, then downgrades to Tier 3 RR
        cycleCounts[3UL] = CoopPhaseScheduler5_232.MaxConsecutiveCyclePlays; // 4
        var actors3 = new List<CoopPhaseScheduler5_232.ActorPhaseSnapshot>
        {
            MkActor(2UL, anyPlay: true),
            MkActor(3UL, cycle: true, drawHasSetup: true, anyPlay: true),
            MkActor(4UL, cycle: true, drawHasSetup: true, anyPlay: true)
        };
        var d3a = CoopPhaseScheduler5_232.SelectNextActorCore(actors3, null, true, 3UL, 3UL, cycleCounts, defers, deferStarts, 1000L);
        Check(d3a.ChosenNetId == 4UL && d3a.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup,
            "CycleSetup cap=4 rotates monopoly from P3 to remaining CycleSetup P4");

        cycleCounts[4UL] = CoopPhaseScheduler5_232.MaxConsecutiveCyclePlays; // 4
        var d3b = CoopPhaseScheduler5_232.SelectNextActorCore(actors3, null, true, 4UL, 4UL, cycleCounts, defers, deferStarts, 1000L);
        Check(d3b.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.DamageOrBlock && d3b.ChosenNetId == 2UL,
            "All CycleSetup budgets exhausted -> downgrades to Tier 3 DamageOrBlock Round-Robin");

        // 4. LethalBypass overrides CycleSetup & TeamSetup
        cycleCounts.Clear();
        var actors4 = new List<CoopPhaseScheduler5_232.ActorPhaseSnapshot>
        {
            MkActor(2UL, cycle: true, drawHasSetup: true, anyPlay: true),
            MkActor(3UL, lethal: true, anyPlay: true)
        };
        var d4 = CoopPhaseScheduler5_232.SelectNextActorCore(actors4, null, false, 0UL, 2UL, cycleCounts, defers, deferStarts, 1000L);
        Check(d4.ChosenNetId == 3UL && d4.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.LethalBypass,
            "LethalBypass (P3) overrides CycleSetup (P2)");

        // 5. DeferEndTurn waits for active CycleSetup teammate, then releases on count/time cap
        var botsOnly = new List<CoopPhaseScheduler5_232.ActorPhaseSnapshot>
        {
            MkActor(2UL, anyPlay: false)
        };
        var teamWithP1Cycle = new List<CoopPhaseScheduler5_232.ActorPhaseSnapshot>
        {
            MkActor(1UL, cycle: true, drawHasSetup: true, anyPlay: true),
            MkActor(2UL, anyPlay: false)
        };
        var d5a = CoopPhaseScheduler5_232.SelectNextActorCore(botsOnly, teamWithP1Cycle, false, 0UL, 0UL, cycleCounts, defers, deferStarts, 1000L);
        Check(d5a.ShouldDeferEndTurn && d5a.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.DeferEndTurn,
            "Bot P2 defers EndTurn while P1 is in CycleSetup");

        defers[2UL] = CoopPhaseScheduler5_232.MaxEndTurnDefersPerBot;
        var d5b = CoopPhaseScheduler5_232.SelectNextActorCore(botsOnly, teamWithP1Cycle, false, 0UL, 0UL, cycleCounts, defers, deferStarts, 1000L);
        Check(!d5b.ShouldDeferEndTurn && d5b.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.EndTurn && d5b.ChosenNetId == 2UL,
            "DeferEndTurn releases EndTurn at defer count cap (zero deadlock)");

        // Also verify millisecond timeout release even if count < MaxEndTurnDefersPerBot
        defers[2UL] = 1;
        deferStarts[2UL] = 1000L;
        var d5c = CoopPhaseScheduler5_232.SelectNextActorCore(botsOnly, teamWithP1Cycle, false, 0UL, 0UL, cycleCounts, defers, deferStarts, 1000L + CoopPhaseScheduler5_232.MaxEndTurnDeferMs);
        Check(!d5c.ShouldDeferEndTurn && d5c.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.EndTurn,
            "DeferEndTurn releases EndTurn at MaxEndTurnDeferMs timeout");

        // Verify teamWithP1Cycle when P1 finishes setup releases P2 immediately
        var teamDone = new List<CoopPhaseScheduler5_232.ActorPhaseSnapshot>
        {
            MkActor(1UL, ready: true, anyPlay: false),
            MkActor(2UL, anyPlay: false)
        };
        defers[2UL] = 0;
        deferStarts[2UL] = 0L;
        var d5d = CoopPhaseScheduler5_232.SelectNextActorCore(botsOnly, teamDone, false, 0UL, 0UL, cycleCounts, defers, deferStarts, 1000L);
        Check(!d5d.ShouldDeferEndTurn && d5d.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.EndTurn,
            "Bot P2 releases EndTurn immediately once P1 finishes turn");
        bool deferActive = CoopPhaseScheduler5_232.ShouldActorDeferEndTurn(2UL, teamWithP1Cycle, false, cycleCounts, defers, deferStarts, 1000L);
        bool deferAfterDone = CoopPhaseScheduler5_232.ShouldActorDeferEndTurn(2UL, teamDone, false, cycleCounts, defers, deferStarts, 1000L);
        Check(deferActive && !deferAfterDone, "ShouldActorDeferEndTurn transitions true -> false when teammate ends turn");

        // 6. Asymmetric P1 <-> Bot yield rule prevents mutual waiting
        bool y1 = CoopPhaseScheduler5_232.ShouldYieldPureAttackByPhase(CoopPhaseScheduler5_232.CoopTurnPhase.DamageOrBlock, CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup);
        bool y2 = CoopPhaseScheduler5_232.ShouldYieldPureAttackByPhase(CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup, CoopPhaseScheduler5_232.CoopTurnPhase.DamageOrBlock);
        bool eq = CoopPhaseScheduler5_232.ShouldYieldPureAttackByPhase(CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup, CoopPhaseScheduler5_232.CoopTurnPhase.CycleSetup);
        Check(y1 && !y2 && !eq, "Asymmetric phase yield order prevents mutual waiting deadlock");

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5232Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5232Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5232Runner.runtimeconfig.json")
    with open(cs_path, "w", encoding="utf-8") as fh:
        fh.write(CS_TEST)
    refs = [f"/r:{os.path.join(STS2_DIR, r)}" for r in (
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll",
        "System.Runtime.dll", "System.Collections.dll", "System.Console.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll"
    )]
    refs.append(f"/r:{MOD_DLL}")
    subprocess.run([CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [cs_path], check=True)
    with open(rc_path, "w", encoding="utf-8") as fh:
        json.dump({
            "runtimeOptions": {
                "tfm": "net9.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"},
                "rollForward": "LatestMajor",
            }
        }, fh)
    dotnet = r"C:\Program Files\dotnet\dotnet.exe"
    proc = subprocess.run([dotnet, "exec", "--additionalprobingpath", STS2_DIR, "--additionalprobingpath", os.path.dirname(MOD_DLL), exe_path], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            os.remove(tmp)
        except OSError:
            pass
    return proc.returncode


if __name__ == "__main__":
    check_source_wiring()
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_232.py")
