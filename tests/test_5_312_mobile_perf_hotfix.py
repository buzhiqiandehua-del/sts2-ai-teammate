#!/usr/bin/env python3
"""
Regression test #5.312: v1.2.6 Mobile Perf & Touch-Drag Hotfix verification.
Covers:
1. 3-copy AiTeammate.dll SHA-256 parity and 3 frozen weight JSON SHA-256 immutability.
2. Static source checks for all 6 core fixes + 3 zero-risk per-frame GC cleanups.
3. Compiled C# runtime checks (Test5312Runner.exe on isolated temp DLL copy):
   - IsMobilePlatform() never caches 0 before Godot initializes; AITEAMMATE_FORCE_MOBILE=1 works immediately.
   - Legacy aiteammate_settings.json without mobilePerfMigrated migrates on non-headless mobile:
     forces HighPerformanceCombatAi=false, SimWorkerServer.Enabled=false, writes back mobilePerfMigrated=true.
   - Post-migration manual highPerformanceCombatAi=true is preserved; SimWorkerServer on mobile still
     requires AITEAMMATE_ENABLE_SIM_WORKER=1.
   - TurnCoordinator dirty-flag / busy-hand guards and cached ActionQueue reflection lookups.
   - CombatNnueEvaluator5_193 ReadActFromRunState / ReadRoomFlagsFromRunState cached PropertyInfo parity.
   - P2DecisionEngine.IsMobileSmoothCombatAiActive() vs Headless zero-drift (4000/28/0ms).
   - ReloadGenerationWatchdog5_262.ObserveState reuses existing WeakReference instances when objects unchanged.
"""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import subprocess
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_DLL = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core\AiTeammate.dll")
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"

CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = shutil.which("dotnet") or r"C:\Program Files\dotnet\dotnet.exe"

FROZEN_WEIGHTS = {
    "nnue_value_weights.json": "D5CBE1A6C2A5DE591670844CBE271AC5892D4EFF659752B80CFBB680E001DC83",
    "combat_cross_attn_weights.json": "57879037593FD88F72DCBAD9353A0023C58E8C6E2C2821C4B96F70719D753E54",
    "card_scores.json": "B074A107E3C0897A47FB879BF968E48EBBCC0281413E8390D2A7EA531D483434",
}

_pass = 0
_fail = 0


def sha256_file(p: Path) -> str:
    h = hashlib.sha256()
    with p.open("rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def check(cond: bool, msg: str) -> None:
    global _pass, _fail
    if cond:
        _pass += 1
        print(f"[PASS] {msg}")
    else:
        _fail += 1
        print(f"[FAIL] {msg}")


CS_RUNNER = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using AiTeammate;

class FakeEncBoss
{
    public string RoomType { get { return "Monster"; } }
    public string Id { get { return "HEART_BOSS_ENCOUNTER"; } }
}

class FakeRoomElite
{
    public string RoomType { get { return "Elite"; } }
    public object Encounter { get { return null; } }
}

class FakeRoomBossViaEnc
{
    public string RoomType { get { return "Monster"; } }
    public object Encounter { get { return new FakeEncBoss(); } }
}

class FakeRunStateA
{
    public int Act { get { return 2; } }
    public object CurrentRoom { get { return new FakeRoomElite(); } }
}

class FakeRunStateB
{
    public int Act { get { return 3; } }
    public object CurrentRoom { get { return new FakeRoomBossViaEnc(); } }
}

class Test5312Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond)
        {
            _pass++;
            Console.WriteLine("[C# PASS] " + msg);
        }
        else
        {
            _fail++;
            Console.WriteLine("[C# FAIL] " + msg);
        }
    }

    static void TestMobileCacheSafety()
    {
        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", null);
        BattleTraceRecorder.ResetMobilePlatformCacheForTests();
        bool initVal = BattleTraceRecorder.IsMobilePlatform();
        FieldInfo fGodotCache = typeof(BattleTraceRecorder).GetField("_cachedGodotMobile", BindingFlags.Static | BindingFlags.NonPublic);
        Check(fGodotCache != null, "_cachedGodotMobile field present");
        int cachedBefore = fGodotCache != null ? (int)fGodotCache.GetValue(null) : -99;
        Check(!initVal, "Before Godot init without force flag: IsMobilePlatform() returns false");
        Check(cachedBefore == -1, "Before Godot init: _cachedGodotMobile stays -1 (not poisoned to 0)");

        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", "1");
        bool forcedVal = BattleTraceRecorder.IsMobilePlatform();
        Check(forcedVal, "AITEAMMATE_FORCE_MOBILE=1 returns true even after prior uninitialized check");
    }

    static void SetHeadlessForTest(bool active)
    {
        FieldInfo fResolved = typeof(HeadlessClimbRuntime).GetField("_headlessResolved", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo fValue = typeof(HeadlessClimbRuntime).GetField("_headlessValue", BindingFlags.Static | BindingFlags.NonPublic);
        if (fValue != null) fValue.SetValue(null, active);
        if (fResolved != null) fResolved.SetValue(null, true);
    }

    static void TestLegacySettingsMigration(string tempDir)
    {
        string settingsPath = Path.Combine(tempDir, "aiteammate_settings.json");
        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", "1");
        Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_SIM_WORKER", null);
        BattleTraceRecorder.ResetMobilePlatformCacheForTests();
        SetHeadlessForTest(false);

        // Step A: legacy config without mobilePerfMigrated
        File.WriteAllText(settingsPath, "{\n  \"highPerformanceCombatAi\": true,\n  \"simWorkerEnabled\": true,\n  \"showSearchTreeUi\": false\n}\n");
        FlowCoordinator.MobilePerfMigrated = false;
        FlowCoordinator.HighPerformanceCombatAi = true;
        FlowCoordinator.HighPerformanceCombatAiExplicitlySet = false;
        SimWorkerServer.Enabled = true;
        SimWorkerServer.ExplicitlyEnabledByConfigOrEnv = false;

        ModEntry.LoadSettings();
        Check(!FlowCoordinator.HighPerformanceCombatAi, "Legacy mobile upgrade forces HighPerformanceCombatAi=false");
        Check(!FlowCoordinator.IsHighPerformanceCombatAiEffective(), "Legacy mobile upgrade makes IsHighPerformanceCombatAiEffective() == false");
        Check(!SimWorkerServer.Enabled, "Legacy mobile upgrade forces SimWorkerServer.Enabled=false");
        Check(!SimWorkerServer.ShouldStartOnCurrentPlatform(), "Legacy mobile upgrade prevents SimWorkerServer start");
        Check(FlowCoordinator.MobilePerfMigrated, "Legacy mobile upgrade sets FlowCoordinator.MobilePerfMigrated=true");

        string migratedJson = File.ReadAllText(settingsPath);
        Check(migratedJson.Contains("\"mobilePerfMigrated\": true"), "Migrated JSON persisted mobilePerfMigrated=true");
        Check(migratedJson.Contains("\"highPerformanceCombatAi\": false"), "Migrated JSON persisted highPerformanceCombatAi=false");
        Check(migratedJson.Contains("\"simWorkerEnabled\": false"), "Migrated JSON persisted simWorkerEnabled=false");

        // Step B: after migration, user manually sets highPerformanceCombatAi=true & simWorkerEnabled=true
        File.WriteAllText(settingsPath, "{\n  \"highPerformanceCombatAi\": true,\n  \"simWorkerEnabled\": true,\n  \"mobilePerfMigrated\": true\n}\n");
        ModEntry.LoadSettings();
        Check(FlowCoordinator.HighPerformanceCombatAi && FlowCoordinator.IsHighPerformanceCombatAiEffective(),
            "Post-migration manual highPerformanceCombatAi=true is honored");
        Check(!SimWorkerServer.ShouldStartOnCurrentPlatform(),
            "Non-headless mobile still blocks SimWorkerServer without AITEAMMATE_ENABLE_SIM_WORKER=1 even if JSON has simWorkerEnabled=true");

        Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_SIM_WORKER", "1");
        ModEntry.LoadSettings();
        Check(SimWorkerServer.ShouldStartOnCurrentPlatform(),
            "Non-headless mobile allows SimWorkerServer only when AITEAMMATE_ENABLE_SIM_WORKER=1");
        Environment.SetEnvironmentVariable("AITEAMMATE_ENABLE_SIM_WORKER", null);
    }

    static void TestTurnCoordinatorDirtyAndReflectionCache()
    {
        FieldInfo fDirty = typeof(TurnCoordinator).GetField("_handVisualsDirty", BindingFlags.Static | BindingFlags.NonPublic);
        Check(fDirty != null, "TurnCoordinator._handVisualsDirty field exists");
        TurnCoordinator.ResetCombatRuntimeState("test-reset");
        Check(fDirty != null && !(bool)fDirty.GetValue(null), "ResetCombatRuntimeState clears _handVisualsDirty");

        TurnCoordinator.MarkPlayerHandVisualsDirty();
        Check(fDirty != null && (bool)fDirty.GetValue(null), "MarkPlayerHandVisualsDirty sets _handVisualsDirty=true");
        TurnCoordinator.RefreshPlayerHandVisuals(null);

        int q1 = TurnCoordinator.GetActionQueueCount(1UL);
        int q2 = TurnCoordinator.GetP2QueuePlayCardCount(2UL);
        Check(q1 == 0 && q2 == 0, "GetActionQueueCount and GetP2QueuePlayCardCount safe when RunManager is null");
    }

    static void TestNnueCachedReflectionParity()
    {
        MethodInfo mAct = typeof(CombatNnueEvaluator5_193).GetMethod("ReadActFromRunState", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        MethodInfo mRoom = typeof(CombatNnueEvaluator5_193).GetMethod("ReadRoomFlagsFromRunState", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Check(mAct != null && mRoom != null, "CombatNnueEvaluator5_193 ReadActFromRunState / ReadRoomFlagsFromRunState found");

        object rsA = new FakeRunStateA();
        object rsB = new FakeRunStateB();
        for (int iter = 0; iter < 3; iter++)
        {
            int actA = (int)mAct.Invoke(null, new object[] { rsA });
            int actB = (int)mAct.Invoke(null, new object[] { rsB });
            object[] argsA = new object[] { rsA, 0f, 0f };
            object[] argsB = new object[] { rsB, 0f, 0f };
            mRoom.Invoke(null, argsA);
            mRoom.Invoke(null, argsB);
            Check(actA == 2 && actB == 3, "Cached ReadAct parity iter=" + iter);
            Check((float)argsA[1] == 1f && (float)argsA[2] == 0f, "Cached ReadRoomFlags Elite parity iter=" + iter);
            Check((float)argsB[1] == 0f && (float)argsB[2] == 1f, "Cached ReadRoomFlags Encounter-Boss parity iter=" + iter);
        }
    }

    static void TestDecisionEngineMobileSmoothVsHeadless()
    {
        Environment.SetEnvironmentVariable("AITEAMMATE_FORCE_MOBILE", "1");
        BattleTraceRecorder.ResetMobilePlatformCacheForTests();
        SetHeadlessForTest(false);
        FlowCoordinator.HighPerformanceCombatAi = false;
        FlowCoordinator.HighPerformanceCombatAiExplicitlySet = true;
        Check(NativeTacticalRlEngine.IsMobileSmoothCombatAiActive(), "Non-headless mobile smooth activates IsMobileSmoothCombatAiActive()");

        FlowCoordinator.HighPerformanceCombatAi = true;
        Check(!NativeTacticalRlEngine.IsMobileSmoothCombatAiActive(), "Mobile high-perf disables IsMobileSmoothCombatAiActive()");

        FlowCoordinator.HighPerformanceCombatAi = false;
        SetHeadlessForTest(true);
        Check(!NativeTacticalRlEngine.IsMobileSmoothCombatAiActive(), "Headless ALWAYS disables IsMobileSmoothCombatAiActive()");
        int nodes, width;
        NativeTacticalRlEngine.GetEffectiveBeamBudget(null, out nodes, out width);
        double budgetMs = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
        Check(nodes == 4000 && width == 28 && budgetMs == 0.0,
            "Headless beam budget remains 4000/28/0.0ms (zero drift)");
        SetHeadlessForTest(false);
    }

    static void TestReloadWatchdogNoWeakRefChurn()
    {
        ReloadGenerationWatchdog5_262.ResetForTests();
        object runObj = new object();
        object roomObj = new object();
        object combatObj = new object();
        bool rChg, rmChg, cChg;

        ReloadGenerationWatchdog5_262.ObserveState(runObj, roomObj, combatObj, 1, out rChg, out rmChg, out cChg, false);
        FieldInfo fRun = typeof(ReloadGenerationWatchdog5_262).GetField("_lastRunRef", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo fRoom = typeof(ReloadGenerationWatchdog5_262).GetField("_lastRoomRef", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo fCombat = typeof(ReloadGenerationWatchdog5_262).GetField("_lastCombatRef", BindingFlags.Static | BindingFlags.NonPublic);
        object wrRun1 = fRun.GetValue(null);
        object wrRoom1 = fRoom.GetValue(null);
        object wrCombat1 = fCombat.GetValue(null);

        ReloadGenerationWatchdog5_262.ObserveState(runObj, roomObj, combatObj, 1, out rChg, out rmChg, out cChg, false);
        object wrRun2 = fRun.GetValue(null);
        object wrRoom2 = fRoom.GetValue(null);
        object wrCombat2 = fCombat.GetValue(null);

        Check(object.ReferenceEquals(wrRun1, wrRun2) && object.ReferenceEquals(wrRoom1, wrRoom2) && object.ReferenceEquals(wrCombat1, wrCombat2),
            "ReloadGenerationWatchdog5_262 preserves WeakReference instances when references are unchanged");
    }

    static int RunAllTests(string tempDir)
    {
        TestMobileCacheSafety();
        TestLegacySettingsMigration(tempDir);
        TestTurnCoordinatorDirtyAndReflectionCache();
        TestNnueCachedReflectionParity();
        TestDecisionEngineMobileSmoothVsHeadless();
        TestReloadWatchdogNoWeakRefChurn();

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }

    public static int Main(string[] args)
    {
        string tempDir = args.Length > 0 ? args[0] : AppDomain.CurrentDomain.BaseDirectory;
        string sts2Dir = args.Length > 1 ? args[1] : null;
        if (!string.IsNullOrEmpty(sts2Dir))
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                string simpleName = new AssemblyName(e.Name).Name;
                string cand1 = Path.Combine(tempDir, simpleName + ".dll");
                if (File.Exists(cand1)) return Assembly.LoadFrom(cand1);
                string cand2 = Path.Combine(sts2Dir, simpleName + ".dll");
                if (File.Exists(cand2)) return Assembly.LoadFrom(cand2);
                return null;
            };
        }
        return RunAllTests(tempDir);
    }
}
"""


def main() -> int:
    # 1. DLL parity & frozen weights immutability
    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(),
          "All 3 AiTeammate.dll outputs exist")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h1, h2, h3 = sha256_file(REPO_DLL), sha256_file(GAME_DLL), sha256_file(SCRATCH_DLL)
        check(h1 == h2 == h3, f"All 3 AiTeammate.dll SHA-256 match ({h1[:16]}...)")

    for name, expected in FROZEN_WEIGHTS.items():
        actual = sha256_file(REPO / "mod" / name)
        check(actual == expected, f"Frozen weight {name} SHA-256 unchanged ({actual[:16]}...)")

    # 2. Static source checks
    bt_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8-sig")
    mod_src = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8-sig")
    flow_src = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8-sig")
    sim_src = (REPO / "src" / "SimWorkerServer.cs").read_text(encoding="utf-8-sig")
    tc_src = (REPO / "src" / "TurnCoordinator.cs").read_text(encoding="utf-8-sig")
    duo_src = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8-sig")
    p2_src = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8-sig")
    nnue_src = (REPO / "src" / "CombatNnueEvaluator5_193.cs").read_text(encoding="utf-8-sig")
    wd_src = (REPO / "src" / "ReloadGenerationWatchdog5_262.cs").read_text(encoding="utf-8-sig")

    check("OperatingSystem.IsAndroid()" in bt_src and "OperatingSystem.IsIOS()" in bt_src,
          "Static #1: IsMobilePlatform checks OperatingSystem.IsAndroid/IsIOS")
    check("ResetMobilePlatformCacheForTests" in bt_src and "bool godotReady = IsGodotInitialized();" in bt_src and "if (godotReady)" in bt_src,
          "Static #1: IsMobilePlatform avoids caching 0 before Godot initialization")
    check("mobilePerfMigrated" in mod_src and "mobilePerfMigrated" in flow_src and "mobile-perf-migration" in mod_src,
          "Static #2: mobilePerfMigrated migration implemented in AiTeammateMod + FlowCoordinator")
    check("AITEAMMATE_ENABLE_SIM_WORKER" in sim_src and "mobileNonHeadless" in sim_src or "IsMobilePlatform()" in sim_src,
          "Static #2: SimWorkerServer gates non-headless mobile on AITEAMMATE_ENABLE_SIM_WORKER=1")
    check("if (IsPlayer1HandBusy(instance2))" in tc_src and "_handVisualsDirty" in tc_src and "MarkPlayerHandVisualsDirty" in tc_src,
          "Static #3: RefreshPlayerHandVisuals busy-guarded and OnProcessTick uses _handVisualsDirty")
    check("peek.Action.Kind == \"end_turn\"" in duo_src,
          "Static #4: TickP2NativeCombat reuses cached plan when only end_turn remains")
    check("hitExact && !HeadlessClimbRuntime.IsHeadlessActive && !isReadOnlyPreview && !FlowCoordinator.ShowSearchTreeUi" in p2_src,
          "Static #4: DecideLiveDetailedCore safely reuses hitExact cache in non-headless non-UI mode")
    check("if (FlowCoordinator.ShowSearchTreeUi)" in p2_src,
          "Static #5: CaptureSearchTreeSnapshot gated solely on ShowSearchTreeUi (skipped when UI off including headless)")
    check("ConcurrentDictionary<Type, PropertyInfo>" in nnue_src and "ReadActFromRunState" in nnue_src,
          "Static #5: CombatNnueEvaluator5_193 caches Act/Room/Encounter PropertyInfo lookups")
    check("IsMobileSmoothCombatAiActive()" in p2_src and "isMobileSmooth && depth == 0" in p2_src,
          "Static #5: Mobile smooth mode applies depth==0 budget cutoff & skips TerminalResidual")
    check("!object.ReferenceEquals(prevRun, runState)" in wd_src and "!object.ReferenceEquals(prevCombat, combatState)" in wd_src,
          "Static #6: ReloadGenerationWatchdog5_262 skips WeakReference allocation when unchanged")
    check("_fieldActionQueueSetActionQueues" in tc_src and "_fieldP2QueueActionQueues" in tc_src,
          "Static #6: TurnCoordinator caches ActionQueue reflection lookups")
    check("if (!BattleTraceRecorder.ShouldRecordTraces()) return;" in bt_src and "_playCardActionCardField" in bt_src,
          "Static #6: BattleTraceCardPlayPatch early-returns & caches _card FieldInfo")

    idx_phase = duo_src.find("bool inPhaseOne = cm.EndingPlayerTurnPhaseOne")
    idx_humans = duo_src.find("var livingHumans = LocalSquadManager5_209.FillLivingHumanPlayers(cs, _reusableLivingHumansBuf);", idx_phase - 600 if idx_phase > 600 else 0)
    if idx_humans < 0:
        idx_humans = duo_src.find("var livingHumans = LocalSquadManager5_209.GetLivingHumanPlayers(cs);", idx_phase - 600 if idx_phase > 600 else 0)
    check(0 < idx_phase < idx_humans,
          "Static #6: CheckEndTurnPhaseOneWatchdog evaluates inPhaseOne before FillLivingHumanPlayers/GetLivingHumanPlayers")

    # 3. Compile & run C# Test5312Runner against an isolated temp copy of AiTeammate.dll
    with tempfile.TemporaryDirectory(prefix="test5312_") as tmp_str:
        tmp_dir = Path(tmp_str)
        temp_mod_dll = tmp_dir / "AiTeammate.dll"
        shutil.copy2(REPO_DLL, temp_mod_dll)
        for dep in ("AiTeammate.json", "nnue_value_weights.json", "combat_cross_attn_weights.json", "card_scores.json"):
            src_dep = REPO / "mod" / dep
            if src_dep.exists():
                shutil.copy2(src_dep, tmp_dir / dep)

        cs_path = tmp_dir / "Test5312Runner.cs"
        exe_path = tmp_dir / "Test5312Runner.exe"
        rc_path = tmp_dir / "Test5312Runner.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Runtime.Extensions.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
            "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{temp_mod_dll}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd.append(f"/r:{rp}")
        cmd.append(str(cs_path))

        comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if comp.stdout:
            print(comp.stdout)
        if comp.stderr:
            print(comp.stderr)
        check(comp.returncode == 0, f"C# Test5312Runner compiled cleanly (rc={comp.returncode})")

        if comp.returncode == 0:
            rc_path.write_text(json.dumps({
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                    "additionalProbingPaths": [str(STS2_DIR)],
                }
            }), encoding="utf-8")
            proc = subprocess.run(
                [DOTNET, "exec", str(exe_path), str(tmp_dir), str(STS2_DIR)],
                capture_output=True, text=True, encoding="utf-8", errors="replace",
            )
            if proc.stdout:
                print(proc.stdout)
            if proc.stderr:
                print(proc.stderr)
            check(proc.returncode == 0, f"C# Test5312Runner passed all runtime assertions (rc={proc.returncode})")

    print(f"\n[test_5_312_mobile_perf_hotfix] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
