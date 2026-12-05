#!/usr/bin/env python3
"""Directive #5.262 (v1.0.1 Hotfix) verification suite:
1. TreasureVoteRetryPolicy5_237 NEVER permanently deadlocks past attempt 8 and escalates at attempt >= 3.
2. SelectFirstUnclaimedRelicIndex & EvaluateRelicSelection fallback try-catch armor deterministically
   picks first valid unclaimed relic (idx=0 or first non-taken index).
3. 3P/4P staggered voting (1 bot per tick) & per-bot try-catch isolation + OnPicked 3-arg / PickRelicLocally.
4. ReloadGenerationWatchdog5_262: new RunState / CurrentRoom / CombatState references or RoundNumber
   regression bump RunGen/RoomGen/CombatGen, invalidate stale tokens, and reset TreasureVoteRetryPolicy
   and AutopilotFuse transient caches.
5. AiTeammate.json version == "1.0.1".
"""

from __future__ import annotations

import json
import subprocess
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
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;

public static class Test5262Runner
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
        // 1. TreasureVoteRetryPolicy5_237 never deadlocks past attempt 8 & escalates at attempt >= 3
        FlowPatches.TreasureVoteRetryPolicy5_237.Reset();
        bool allTwelveSucceeded = true;
        int lastAtt = 0;
        for (int k = 1; k <= 12; k++)
        {
            int att;
            bool ok = FlowPatches.TreasureVoteRetryPolicy5_237.ShouldAttemptVote(2UL, 9, false, 100.0 + k * 2.0, out att);
            if (!ok || att != k) { allTwelveSucceeded = false; break; }
            lastAtt = att;
        }
        Check(allTwelveSucceeded && lastAtt == 12,
            "TreasureVoteRetryPolicy5_237 retries cleanly past 8 attempts while unvoted (att=" + lastAtt + ")");
        Check(!FlowPatches.TreasureVoteRetryPolicy5_237.ShouldEscalateToDirectPick(1)
            && !FlowPatches.TreasureVoteRetryPolicy5_237.ShouldEscalateToDirectPick(2)
            && FlowPatches.TreasureVoteRetryPolicy5_237.ShouldEscalateToDirectPick(3),
            "ShouldEscalateToDirectPick turns true at attempt >= 3");

        // 2. Fallback unclaimed relic selection determinism
        int fb0 = FlowPatches.TreasureVoteRetryPolicy5_237.SelectFirstUnclaimedRelicIndex(3, null);
        int fb1 = FlowPatches.TreasureVoteRetryPolicy5_237.SelectFirstUnclaimedRelicIndex(3, new int[] { 0 });
        int fbAllTaken = FlowPatches.TreasureVoteRetryPolicy5_237.SelectFirstUnclaimedRelicIndex(2, new int[] { 0, 1 });
        Check(fb0 == 0 && fb1 == 1 && fbAllTaken == 0,
            "SelectFirstUnclaimedRelicIndex picks first unclaimed (" + fb0 + ", " + fb1 + ", fallback=" + fbAllTaken + ")");

        // 3. EvaluateRelicSelection handles fallback safely on null/missing runState without throwing
        string pId, src, cErr, scStr;
        int cIdx;
        var dummyRelics = new List<MegaCrit.Sts2.Core.Models.RelicModel>();
        bool threw = false;
        try
        {
            FlowCoordinator.EvaluateRelicSelection(null, dummyRelics, new int[] { 0 }, out pId, out src, out cIdx, out cErr, out scStr);
        }
        catch { threw = true; cIdx = -1; }
        Check(!threw && cIdx == 0, "EvaluateRelicSelection never throws on empty/null inputs (idx=" + cIdx + ")");

        // 4. ReloadGenerationWatchdog5_262: object-identity + RoundNumber regression
        ReloadGenerationWatchdog5_262.ResetForTests();
        AutopilotFuse.ResetForTests();
        AutopilotFuse.TripCircuit("relic", "floor9_test");
        Check(AutopilotFuse.IsOpen("relic", "floor9_test"), "Setup: AutopilotFuse circuit opened");

        object run1 = new object();
        object room1 = new object();
        object combat1 = new object();
        bool rChg, rmChg, cChg;
        bool rel0 = ReloadGenerationWatchdog5_262.ObserveState(run1, room1, combat1, 3, out rChg, out rmChg, out cChg, true);
        int capRun = ReloadGenerationWatchdog5_262.RunGen;
        int capRoom = ReloadGenerationWatchdog5_262.RoomGen;
        int capCombat = ReloadGenerationWatchdog5_262.CombatGen;
        Check(!rel0 && ReloadGenerationWatchdog5_262.IsTokenCurrent(capRun, capRoom, capCombat),
            "Initial state capture has no reload and token stays current");

        // Same combat instance, RoundNumber regresses 3 -> 1 (in-place Fast-SL)
        bool relRound = ReloadGenerationWatchdog5_262.ObserveState(run1, room1, combat1, 1, out rChg, out rmChg, out cChg, true);
        Check(relRound && cChg && !ReloadGenerationWatchdog5_262.IsTokenCurrent(capRun, capRoom, capCombat),
            "RoundNumber regression (3->1) bumps CombatGen and invalidates stale token");
        Check(!AutopilotFuse.IsOpen("relic", "floor9_test"),
            "Reload purge resets AutopilotFuse circuit breakers");

        // Combat ends normally (combatState becomes null on same run/room) -> must NOT fire reload purge
        int capRoomBeforeWin = ReloadGenerationWatchdog5_262.RoomGen;
        bool relEnd = ReloadGenerationWatchdog5_262.ObserveState(run1, room1, null, -1, out rChg, out rmChg, out cChg, true);
        Check(!relEnd && ReloadGenerationWatchdog5_262.RoomGen == capRoomBeforeWin,
            "Normal combat end (combatState -> null) preserves RoomGen without spurious purge");

        // Same-floor new RunState instance (Quick-SL reloading whole RunState)
        int attBefore;
        FlowPatches.TreasureVoteRetryPolicy5_237.ShouldAttemptVote(2UL, 9, false, 200.0, out attBefore);
        object run2 = new object();
        object room2 = new object();
        bool relRun = ReloadGenerationWatchdog5_262.ObserveState(run2, room2, null, -1, out rChg, out rmChg, out cChg, true);
        int attAfter;
        FlowPatches.TreasureVoteRetryPolicy5_237.ShouldAttemptVote(2UL, 9, false, 200.1, out attAfter);
        Check(relRun && rChg && ReloadGenerationWatchdog5_262.RunGen > capRun && attAfter == 1,
            "New RunState reference bumps RunGen (" + ReloadGenerationWatchdog5_262.RunGen + ") and resets TreasureVoteRetryPolicy (attAfter=" + attAfter + ")");

        // 5. #5.262b Smooth-Mode beam budget across 2P/3P/4P + wall-clock cap + HighPerf/Headless parity
        Func<int, CombatState> makePlayersCs = delegate(int count)
        {
            var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
            var players = new List<Player>();
            for (int i = 0; i < count; i++)
            {
                players.Add((Player)FormatterServices.GetUninitializedObject(typeof(Player)));
            }
            FieldInfo fp = typeof(CombatState).GetField("_players", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fp != null) fp.SetValue(cs, players);
            PropertyInfo pp = typeof(CombatState).GetProperty("Players", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (pp != null && pp.CanWrite) pp.SetValue(cs, players, null);
            return cs;
        };

        string origHeadlessEnv = Environment.GetEnvironmentVariable("AITEAMMATE_HEADLESS");
        string origPerfEnv = Environment.GetEnvironmentVariable("AITEAMMATE_HIGH_PERF_AI");
        bool origHiPerf = FlowCoordinator.HighPerformanceCombatAi;
        try
        {
            CombatState cs2p = makePlayersCs(2);
            CombatState cs3p = makePlayersCs(3);
            CombatState cs4p = makePlayersCs(4);

            // Smooth Mode (rendered, HighPerformanceCombatAi=false) -> 600 / 10 & 25.0 ms cap for 2P, 3P, 4P
            Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", "0");
            Environment.SetEnvironmentVariable("AITEAMMATE_HIGH_PERF_AI", null);
            HeadlessClimbRuntime.ResetForTests();
            FlowCoordinator.HighPerformanceCombatAi = false;

            int n2, w2, n3, w3, n4, w4;
            NativeTacticalRlEngine.GetEffectiveBeamBudget(cs2p, out n2, out w2);
            NativeTacticalRlEngine.GetEffectiveBeamBudget(cs3p, out n3, out w3);
            NativeTacticalRlEngine.GetEffectiveBeamBudget(cs4p, out n4, out w4);
            double tSmooth = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
            Check(n2 == 600 && w2 == 10 && n3 == 600 && w3 == 10 && n4 == 600 && w4 == 10 && Math.Abs(tSmooth - 25.0) < 0.001,
                string.Format("Smooth mode uses 600/10 & 25.0ms across 2P/3P/4P (2P={0}/{1}, 3P={2}/{3}, 4P={4}/{5}, cap={6:F1}ms)", n2, w2, n3, w3, n4, w4, tSmooth));

            // High Performance Mode (rendered, HighPerformanceCombatAi=true) -> 4000 / 28 & 0.0 ms (uncapped)
            FlowCoordinator.HighPerformanceCombatAi = true;
            int nh, wh;
            NativeTacticalRlEngine.GetEffectiveBeamBudget(cs2p, out nh, out wh);
            double tHi = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
            Check(nh == 4000 && wh == 28 && tHi == 0.0,
                string.Format("High Performance mode keeps 4000/28 & uncapped time ({0}/{1}, cap={2:F1}ms)", nh, wh, tHi));

            // Headless Mode (AITEAMMATE_HEADLESS=1 even with HighPerformanceCombatAi=false) -> 4000 / 28 & 0.0 ms
            FlowCoordinator.HighPerformanceCombatAi = false;
            Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", "1");
            HeadlessClimbRuntime.ResetForTests();
            int nl, wl;
            NativeTacticalRlEngine.GetEffectiveBeamBudget(cs2p, out nl, out wl);
            double tHeadless = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
            Check(nl == 4000 && wl == 28 && tHeadless == 0.0,
                string.Format("Headless mode keeps 4000/28 & uncapped time ({0}/{1}, cap={2:F1}ms)", nl, wl, tHeadless));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS", origHeadlessEnv);
            Environment.SetEnvironmentVariable("AITEAMMATE_HIGH_PERF_AI", origPerfEnv);
            HeadlessClimbRuntime.ResetForTests();
            FlowCoordinator.HighPerformanceCombatAi = origHiPerf;
        }

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    manifest = json.loads((REPO / "mod" / "AiTeammate.json").read_text(encoding="utf-8"))
    deployed_manifest = json.loads((MOD_DIR / "AiTeammate.json").read_text(encoding="utf-8"))
    check(manifest.get("version") == "1.0.1" and deployed_manifest.get("version") == "1.0.1",
          f"Manifest version bumped to 1.0.1 (repo={manifest.get('version')}, deployed={deployed_manifest.get('version')})")

    frp = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8", errors="replace")
    ldh = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8", errors="replace")
    pde = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8", errors="replace")
    check("emittedVoteThisTick" in frp and "treasure relic per-bot" in frp,
          "CheckAndPickP2TreasureRelic staggers 1 bot per poll cycle with per-bot try-catch isolation")
    check("PickRelicLocally" in ldh and "\"_currentRound\"" in ldh and "typeof(Nullable<int>), typeof(int)" in ldh,
          "EnqueueP2RelicVote reads _currentRound, escalates to PickRelicLocally, and uses 3-arg OnPicked")
    check("GetEffectiveBeamTimeBudgetMs" in pde and "(nodesEvaluated & 31) == 0" in pde and "beamTimeBudgetHit" in pde,
          "P2DecisionEngine checks GetEffectiveBeamTimeBudgetMs every 32 expanded nodes")

    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5262Runner.cs"
    exe_path = scratch_bin / "Test5262Runner.exe"
    rc_path = scratch_bin / "Test5262Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.ComponentModel.Primitives.dll", "System.Console.dll",
            "System.Diagnostics.Process.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll",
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
    check(proc.returncode == 0, f"C# Test5262Runner exited rc={proc.returncode}")

    print(f"\n[test_5_262] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
