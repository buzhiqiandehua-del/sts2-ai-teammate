#!/usr/bin/env python3
"""Directive #5.264 (v1.1.0 Emergency Compat & Floor-0 Blackscreen Fix) verification suite:
1. PendingCombatSyncRetryQueue & ResolveBotPlayerForSync:
   - Empty RunState / botPlayer queues retry without dropping; deduplicates per BotNetId
   - 3P/4P (botId=2/3/4) queue independently
   - 120ms initial delay & 150ms throttle; RunGen change invalidates stale entries; 15.0s timeout cleans up
2. OrtNativeBootstrap.EvaluateNativeProbeResult & AlphaDefectMacroEngine exception safety:
   - Empty path or TryLoad=false strictly returns false with explicit error (zero false positives)
   - All AlphaDefectMacroEngine public Evaluate* entrypoints fail safely without throwing
3. AiTeammateMod.ResolveSettingsPathCandidates & defaults:
   - Assembly.Location directory prioritized first (Steam Workshop compat)
   - Hardcoded default JSON & parse defaults keep useNativeCombatEngine == true
4. ObserverMode.IsVanillaSingleplayerSilent:
   - Pure singleplayer (NetGameType=1, PlayerCount=1) -> true
   - LocalDuoHost (IsLocalDuoHostActive=true), headless/AutoTest (isHeadlessOrAutoTest=true),
     multiplayer (PlayerCount>=2), and pre-run main menu (HasRunState=false) -> false
5. Static source assertions:
   - EventSynchronizerPendingProbePatch uses CallDeferred & IsRoomGenCurrent
   - NEventRoomReadyGuardPatch.Finalizer returns __exception in Observer/Singleplayer silent mode
   - HandlePostAct3VictoryAndCredits guards NAncientEventLayout with CurrentActIndex >= 2 / TheArchitect
   - StopHost & PurgeAllTransientStates clear pending combat sync retries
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
using AiTeammate.AlphaDefect;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

public static class Test5264Runner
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

    static Player MakePlayerWithNetId(ulong netId)
    {
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        FieldInfo fn = typeof(Player).GetField("<NetId>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fn != null) fn.SetValue(p, netId);
        return p;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // 1. PendingCombatSyncRetryQueue & ResolveBotPlayerForSync
        var q = new PendingCombatSyncRetryQueue();
        q.EnqueueOrKeep(2UL, 1, 1, 10.00);
        q.EnqueueOrKeep(2UL, 1, 1, 10.05); // duplicate same-run must keep original EnqueuedAtSec=10.00
        q.EnqueueOrKeep(3UL, 1, 1, 10.01);
        q.EnqueueOrKeep(4UL, 1, 1, 10.02);
        PendingCombatSyncRetryItem snap2;
        bool has2 = q.TryGetItemSnapshot(2UL, out snap2);
        Check(q.Count == 3 && has2 && Math.Abs(snap2.EnqueuedAtSec - 10.00) < 0.0001 && Math.Abs(snap2.NextRetryAtSec - 10.12) < 0.0001,
            "PendingCombatSyncRetryQueue queues 2P/3P/4P independently & deduplicates Bot 2 without resetting schedule");

        List<ulong> expired, stale;
        var dueTooEarly = q.CollectDueAndPrune(10.10, 1, out expired, out stale);
        Check(dueTooEarly.Count == 0 && expired.Count == 0 && stale.Count == 0,
            "PendingCombatSyncRetryQueue respects initial 120ms backoff before first retry");

        var dueFirst = q.CollectDueAndPrune(10.16, 1, out expired, out stale);
        Check(dueFirst.Count == 3 && dueFirst[0].AttemptCount == 1,
            "PendingCombatSyncRetryQueue emits all 3P/4P due retries after initial delay (due=" + dueFirst.Count + ")");

        // 150ms throttle: 10.25 is only +90ms after 10.16 -> must wait until 10.31
        var dueThrottled = q.CollectDueAndPrune(10.25, 1, out expired, out stale);
        Check(dueThrottled.Count == 0,
            "PendingCombatSyncRetryQueue throttles retries to 150ms interval");

        var dueSecond = q.CollectDueAndPrune(10.32, 1, out expired, out stale);
        Check(dueSecond.Count == 3 && dueSecond[0].AttemptCount == 2,
            "PendingCombatSyncRetryQueue triggers retry #2 after 150ms interval");

        // Timeout > 15.0s expires remaining entries
        var dueExpired = q.CollectDueAndPrune(25.50, 1, out expired, out stale);
        Check(expired.Count == 3 && q.Count == 0 && dueExpired.Count == 0,
            "PendingCombatSyncRetryQueue expires and removes entries past 15.0s window");

        // RunGen change automatically invalidates stale entries
        q.EnqueueOrKeep(2UL, 3, 5, 30.0);
        q.EnqueueOrKeep(4UL, 3, 5, 30.0);
        var dueStale = q.CollectDueAndPrune(30.20, 4, out expired, out stale);
        Check(stale.Count == 2 && q.Count == 0 && dueStale.Count == 0,
            "PendingCombatSyncRetryQueue invalidates stale items immediately when RunGen changes");

        // ResolveBotPlayerForSync resolves P2/P3/P4 cleanly (and returns null when RunState is null)
        Check(LocalLoopbackTestNetHost.ResolveBotPlayerForSync(null, 2UL) == null,
            "ResolveBotPlayerForSync returns null safely when RunState is null");
        var rsSync = (RunState)FormatterServices.GetUninitializedObject(typeof(RunState));
        var pList = new List<Player> { MakePlayerWithNetId(1UL), MakePlayerWithNetId(2UL), MakePlayerWithNetId(3UL), MakePlayerWithNetId(4UL) };
        FieldInfo fpPlayers = typeof(RunState).GetField("_players", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fpPlayers != null) fpPlayers.SetValue(rsSync, pList);
        Check(LocalLoopbackTestNetHost.ResolveBotPlayerForSync(rsSync, 3UL) == pList[2]
            && LocalLoopbackTestNetHost.ResolveBotPlayerForSync(rsSync, 4UL) == pList[3],
            "ResolveBotPlayerForSync resolves 3P/4P bot slots cleanly");

        // 2. OrtNativeBootstrap.EvaluateNativeProbeResult
        string ortErr;
        bool pEmpty = OrtNativeBootstrap.EvaluateNativeProbeResult(null, true, out ortErr);
        bool pEmptyStr = OrtNativeBootstrap.EvaluateNativeProbeResult("", true, out ortErr);
        bool pLoadFail = OrtNativeBootstrap.EvaluateNativeProbeResult(@"F:\Fake\onnxruntime.dll", false, out ortErr);
        string ortErrOk;
        bool pOk = OrtNativeBootstrap.EvaluateNativeProbeResult(@"F:\Fake\onnxruntime.dll", true, out ortErrOk);
        Check(!pEmpty && !pEmptyStr && !pLoadFail && !string.IsNullOrEmpty(ortErr) && pOk && ortErrOk == null,
            "OrtNativeBootstrap.EvaluateNativeProbeResult prevents false positives & surfaces explicit errors");

        // 3. AiTeammateMod.ResolveSettingsPathCandidates & UseNativeCombatEngine default
        string workshopDll = @"D:\SteamLibrary\steamapps\workshop\content\2868840\3850470915\AiTeammate.dll";
        string gameBase = @"D:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string[] candsWorkshop = AiTeammateMod.ResolveSettingsPathCandidates(workshopDll, gameBase, @"C:\Work");
        Check(candsWorkshop.Length >= 3
            && string.Equals(candsWorkshop[0], @"D:\SteamLibrary\steamapps\workshop\content\2868840\3850470915\aiteammate_settings.json", StringComparison.OrdinalIgnoreCase),
            "ResolveSettingsPathCandidates prioritizes Assembly.Location dir (Workshop compat): " + (candsWorkshop.Length > 0 ? candsWorkshop[0] : "none"));

        string[] candsEmptyAsm = AiTeammateMod.ResolveSettingsPathCandidates(null, gameBase, @"C:\Work");
        Check(candsEmptyAsm.Length >= 2 && candsEmptyAsm[0].IndexOf("workshop", StringComparison.OrdinalIgnoreCase) >= 0,
            "ResolveSettingsPathCandidates probes Workshop fallback cleanly when Assembly.Location is empty");

        string defJson = AiTeammateMod.GetDefaultSettingsJson();
        bool parsedNativeDefault = AiTeammateMod.ParseBoolSetting(defJson, "useNativeCombatEngine", false);
        bool parsedMissingFallback = AiTeammateMod.ParseBoolSetting("{}", "useNativeCombatEngine", true);
        Check(parsedNativeDefault && parsedMissingFallback && TurnCoordinator.UseNativeCombatEngine,
            "Default JSON & parser default & TurnCoordinator fallback all enable UseNativeCombatEngine=true");

        // 4. ObserverMode.IsVanillaSingleplayerSilent
        var rtSpNet = new ObserverRuntimeInfo { HasNetService = true, NetGameType = 1, PlayerCount = 1, IsLocalDuoHostActive = false, HasRunState = true };
        var rtSpOffline = new ObserverRuntimeInfo { HasNetService = false, IsSingleplayerOrFakeMultiplayer = true, PlayerCount = 1, IsLocalDuoHostActive = false, HasRunState = true };
        var rtMainMenu = new ObserverRuntimeInfo { HasNetService = false, IsSingleplayerOrFakeMultiplayer = true, PlayerCount = 1, IsLocalDuoHostActive = false, HasRunState = false };
        var rtLocalDuo1P = new ObserverRuntimeInfo { HasNetService = true, NetGameType = 2, PlayerCount = 1, IsLocalDuoHostActive = true, HasRunState = true };
        var rtLocalDuo2P = new ObserverRuntimeInfo { HasNetService = true, NetGameType = 2, PlayerCount = 2, IsLocalDuoHostActive = true, HasRunState = true };
        var rtMulti2P = new ObserverRuntimeInfo { HasNetService = true, NetGameType = 2, PlayerCount = 2, IsLocalDuoHostActive = false, HasRunState = true };

        Check(ObserverMode.IsVanillaSingleplayerSilent(rtSpNet, false)
            && ObserverMode.IsVanillaSingleplayerSilent(rtSpOffline, false),
            "IsVanillaSingleplayerSilent returns true for vanilla singleplayer (NetGameType=1 or offline active run)");
        Check(!ObserverMode.IsVanillaSingleplayerSilent(rtSpNet, true)
            && !ObserverMode.IsVanillaSingleplayerSilent(rtLocalDuo1P, false)
            && !ObserverMode.IsVanillaSingleplayerSilent(rtLocalDuo2P, false)
            && !ObserverMode.IsVanillaSingleplayerSilent(rtMulti2P, false)
            && !ObserverMode.IsVanillaSingleplayerSilent(rtMainMenu, false)
            && !ObserverMode.IsVanillaSingleplayerSilent(null, false),
            "IsVanillaSingleplayerSilent returns false for Headless/AutoTest, LocalDuoHost, Multiplayer(>=2), MainMenu, and null");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # Check default JSON in AiTeammateMod & deployed settings
    mod_cs = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8", errors="replace")
    frp_cs = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8", errors="replace")
    ldh_cs = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8", errors="replace")
    wd_cs = (REPO / "src" / "ReloadGenerationWatchdog5_262.cs").read_text(encoding="utf-8", errors="replace")
    engine_cs = (REPO / "src" / "AlphaDefect" / "AlphaDefectMacroEngine.cs").read_text(encoding="utf-8", errors="replace")

    # 5. Static source assertions
    check('\\"useNativeCombatEngine\\": true' in mod_cs and 'ParseBoolSetting(content, "useNativeCombatEngine", true)' in mod_cs,
          "AiTeammateMod.cs default JSON & ParseBoolSetting default set useNativeCombatEngine=true")
    check("EventSynchronizerPendingProbePatch" in frp_cs and "CallDeferred()" in frp_cs and "IsRoomGenCurrent" in frp_cs,
          "EventSynchronizerPendingProbePatch uses CallDeferred() + ReloadGenerationWatchdog5_262.IsRoomGenCurrent")
    check("ObserverMode.IsVanillaSingleplayerSilent()" in frp_cs and "return __exception;" in frp_cs,
          "NEventRoomReadyGuardPatch.Finalizer preserves __exception in Observer/Singleplayer silent mode")
    check("CurrentActIndex >= 2" in ldh_cs and "TheArchitect" in ldh_cs and "THE_ARCHITECT" in ldh_cs,
          "HandlePostAct3VictoryAndCredits gates NAncientEventLayout with Act 3 (CurrentActIndex >= 2) / TheArchitect")
    check("_pendingCombatSyncRetries.Clear()" in ldh_cs and "ClearPendingCombatSyncRetries()" in wd_cs,
          "StopHost and ReloadGenerationWatchdog5_262.PurgeAllTransientStates clear pending combat sync retries")

    # Check every public Evaluate* entrypoint in AlphaDefectMacroEngine.cs wraps body cleanly in outer try-catch
    eval_methods = [
        "EvaluateCardRewardOptions", "EvaluateCardReward", "EvaluateRelicChoice",
        "EvaluateAncientEventRelic", "EvaluateRestSite", "EvaluateSmithUpgrade",
        "EvaluateDeckCardSelect", "EvaluateShop", "EvaluateMapRouteVote", "EvaluateEvent",
    ]
    all_wrapped = True
    for name in eval_methods:
        idx = engine_cs.find(f"public static MacroDecisionResult {name}(")
        if idx < 0:
            all_wrapped = False
            break
        open_brace = engine_cs.find("{", idx)
        snippet = engine_cs[open_brace:open_brace + 120]
        if "try\n" not in snippet and "try\r\n" not in snippet:
            all_wrapped = False
            print(f"[FAIL] Missing outer try right after opening brace of {name}")
            break
    check(all_wrapped, f"All {len(eval_methods)} AlphaDefectMacroEngine public Evaluate* entrypoints wrap body in outer try-catch")

    # Verify default JSON parses cleanly as JSON with required flags
    settings_repo = json.loads((REPO / "mod" / "aiteammate_settings.json").read_text(encoding="utf-8"))
    check(settings_repo.get("useNativeCombatEngine") is True
          and settings_repo.get("highPerformanceCombatAi") is True
          and settings_repo.get("waitForHumanFirst") is False
          and settings_repo.get("autoAdvanceUnknownModModal") is False,
          "mod/aiteammate_settings.json preserves expected defaults (useNativeCombatEngine=true, highPerformanceCombatAi=true, waitForHumanFirst=false, autoAdvanceUnknownModModal=false)")

    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5264Runner.cs"
    exe_path = scratch_bin / "Test5264Runner.exe"
    rc_path = scratch_bin / "Test5264Runner.runtimeconfig.json"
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
    check(proc.returncode == 0, f"C# Test5264Runner exited rc={proc.returncode}")

    print(f"\n[test_5_264_blackscreen_compat] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
