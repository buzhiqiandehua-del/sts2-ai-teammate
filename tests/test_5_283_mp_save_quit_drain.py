#!/usr/bin/env python3
"""Directive #5.283 verification suite (test_5_283_mp_save_quit_drain):
1. Static source-contract checks, strict C# 5 syntax checks, and dual-side DLL SHA-256 sync.
2. Offline C# Runtime Unit Tests (Test5283Runner against real AiTeammate.dll + sts2.dll):
   - AwaitPreloadSessionsDrainAsync normal drain (~3 polls -> true)
   - AwaitPreloadSessionsDrainAsync immediate drain (0 pending -> true)
   - AwaitPreloadSessionsDrainAsync timeout fail-open (always pending -> false near timeoutMs)
   - AwaitPreloadSessionsDrainAsync exception fail-open (delegate throws -> true)
   - LoadCommonAndMainMenuAssetsPostfix zero-startup-intrusion (RunManager.Instance == null -> passthrough)
   - LocalDuoHost.RunCleanUpPostfix clears _resolvedChoiceIds, _handledRewardsSetIds,
     _cachedEnemyTurnAction, _cachedEnemyTurnRound even when HybridRoomRoster had bots
"""

from __future__ import annotations

import hashlib
import json
import re
import shutil
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core")
GAME_DLL = GAME_MOD_DIR / "AiTeammate.dll"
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
    no_comments = re.sub(r"/\*.*?\*/", "", no_comments, flags=re.S)
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


CS_RUNNER = r"""
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models.Characters;

class Program
{
    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string name = new AssemblyName(e.Name).Name + ".dll";
            string cand = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            string candMod = Path.Combine(@"F:\dev\AiTeammate\mod", name);
            if (File.Exists(candMod)) return Assembly.LoadFrom(candMod);
            return null;
        };

        Type runnerType = typeof(Program).Assembly.GetType("Test5283Runner");
        MethodInfo m = runnerType.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public static class Test5283Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Assert(bool cond, string msg)
    {
        if (cond)
        {
            _pass++;
            Console.WriteLine("[CS PASS] " + msg);
        }
        else
        {
            _fail++;
            Console.WriteLine("[CS FAIL] " + msg);
        }
    }

    public static int RunTests()
    {
        Type bridgeType = typeof(HybridMultiplayerHostBridge);
        MethodInfo drainMethod = bridgeType.GetMethod(
            "AwaitPreloadSessionsDrainAsync",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo postfixMethod = bridgeType.GetMethod(
            "LoadCommonAndMainMenuAssetsPostfix",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

        Assert(drainMethod != null, "AwaitPreloadSessionsDrainAsync method found via reflection");
        Assert(postfixMethod != null, "LoadCommonAndMainMenuAssetsPostfix method found via reflection");

        // (a) Normal drain after ~3 polls
        if (drainMethod != null)
        {
            int pollCount = 0;
            Func<bool> threePollsPending = delegate()
            {
                pollCount++;
                return pollCount < 3;
            };
            Stopwatch sw = Stopwatch.StartNew();
            Task<bool> t = (Task<bool>)drainMethod.Invoke(null, new object[] { threePollsPending, 3000, 16 });
            bool drained = t.GetAwaiter().GetResult();
            sw.Stop();
            Assert(drained, "Normal drain returns true after 3 polls");
            Assert(pollCount == 3, "Normal drain polled exactly 3 times (actual=" + pollCount + ")");
            Assert(sw.ElapsedMilliseconds < 1000, "Normal drain completed well below timeout (" + sw.ElapsedMilliseconds + "ms)");
        }

        // (b) Immediate drain (0 pending)
        if (drainMethod != null)
        {
            int pollCount = 0;
            Func<bool> zeroPending = delegate()
            {
                pollCount++;
                return false;
            };
            Task<bool> t = (Task<bool>)drainMethod.Invoke(null, new object[] { zeroPending, 3000, 16 });
            bool drained = t.GetAwaiter().GetResult();
            Assert(drained, "Immediate drain returns true when 0 sessions pending");
            Assert(pollCount == 1, "Immediate drain polled once (actual=" + pollCount + ")");
        }

        // (c) Timeout fail-open (always pending -> false near timeoutMs)
        if (drainMethod != null)
        {
            Func<bool> alwaysPending = delegate() { return true; };
            Stopwatch sw = Stopwatch.StartNew();
            Task<bool> t = (Task<bool>)drainMethod.Invoke(null, new object[] { alwaysPending, 120, 16 });
            bool drained = t.GetAwaiter().GetResult();
            sw.Stop();
            Assert(!drained, "Timeout fail-open returns false when sessions never drain");
            Assert(sw.ElapsedMilliseconds >= 100 && sw.ElapsedMilliseconds < 2000,
                "Timeout fail-open returned near timeoutMs without deadlock (" + sw.ElapsedMilliseconds + "ms)");
        }

        // (d) Exception fail-open (delegate throws -> true immediately)
        if (drainMethod != null)
        {
            Func<bool> throwsEx = delegate()
            {
                throw new InvalidOperationException("simulated asset loader probe fault");
            };
            Task<bool> t = (Task<bool>)drainMethod.Invoke(null, new object[] { throwsEx, 3000, 16 });
            bool drained = t.GetAwaiter().GetResult();
            Assert(drained, "Exception fail-open returns true immediately without propagating");
        }

        // (e) LoadCommonAndMainMenuAssetsPostfix with RunManager.Instance == null passes original Task untouched
        if (postfixMethod != null)
        {
            Task origTask = Task.FromResult(42);
            object[] invokeArgs = new object[] { origTask };
            postfixMethod.Invoke(null, invokeArgs);
            Task resultTask = (Task)invokeArgs[0];
            Assert(object.ReferenceEquals(origTask, resultTask),
                "LoadCommonAndMainMenuAssetsPostfix preserves original Task when RunManager.Instance == null");
        }

        // (f) LocalDuoHost.RunCleanUpPostfix clears hybrid + turn-end state when HybridRoomRoster had bots
        try
        {
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("unit-test-init");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            ulong botId = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            bool regOk = HybridRoomRoster.RegisterVirtualBot(botId, 1, null, null, false);
            Assert(regOk && botId != 0UL && HybridRoomRoster.HasHybridRealMultiplayerBots(),
                "HybridRoomRoster has virtual bot before RunCleanUpPostfix");

            Type duoType = typeof(LocalDuoHost);
            FieldInfo fResolved = duoType.GetField("_resolvedChoiceIds", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fRewards = duoType.GetField("_handledRewardsSetIds", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fCachedAct = duoType.GetField("_cachedEnemyTurnAction", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fCachedRound = duoType.GetField("_cachedEnemyTurnRound", BindingFlags.NonPublic | BindingFlags.Static);

            Assert(fResolved != null && fRewards != null && fCachedAct != null && fCachedRound != null,
                "LocalDuoHost cleanup target fields exist");

            HashSet<int> resolved = (HashSet<int>)fResolved.GetValue(null);
            object rewardsObj = fRewards.GetValue(null);
            MethodInfo rewardsAdd = fRewards.FieldType.GetMethod("Add");
            PropertyInfo rewardsCountProp = fRewards.FieldType.GetProperty("Count");
            resolved.Add(999);
            rewardsAdd.Invoke(rewardsObj, new object[] { 888 });
            fCachedAct.SetValue(null, (Func<Task>)(delegate() { return Task.FromResult(0); }));
            fCachedRound.SetValue(null, 7);

            LocalDuoHost.RunCleanUpPostfix();

            Assert(!HybridRoomRoster.HasHybridRealMultiplayerBots(),
                "RunCleanUpPostfix clears HybridRoomRoster virtual bots");
            Assert(resolved.Count == 0,
                "RunCleanUpPostfix clears _resolvedChoiceIds even after hybrid run");
            Assert(((int)rewardsCountProp.GetValue(rewardsObj, null)) == 0,
                "RunCleanUpPostfix clears _handledRewardsSetIds even after hybrid run");
            Assert(fCachedAct.GetValue(null) == null,
                "RunCleanUpPostfix resets _cachedEnemyTurnAction to null even after hybrid run");
            Assert(((int)fCachedRound.GetValue(null)) == -1,
                "RunCleanUpPostfix resets _cachedEnemyTurnRound to -1 even after hybrid run");
        }
        finally
        {
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("unit-test-finally");
            HybridRoomRoster.SetTestHostContextForUnitTests(false);
        }

        Console.WriteLine("=== C# RUNTIME SUMMARY: pass=" + _pass + " fail=" + _fail + " ===");
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. Dual-side DLL sync check
    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo and game AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        check(sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
              f"Dual-side AiTeammate.dll SHA-256 matches ({sha256_file(REPO_DLL)[:12]}...)")

    # 2. Static source-contract checks
    cs_bridge = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    check("LoadCommonAndMainMenuAssets" in cs_bridge
          and "LoadCommonAndMainMenuAssetsPostfix" in cs_bridge
          and "AwaitMainMenuAssetLoaderDrainAsync" in cs_bridge
          and "AwaitPreloadSessionsDrainAsync" in cs_bridge,
          "HybridMultiplayerHostBridge defines PreloadManager.LoadCommonAndMainMenuAssets Postfix and drain helpers")
    check("RunManager.Instance == null || !RunManager.Instance.IsInProgress" in cs_bridge,
          "LoadCommonAndMainMenuAssetsPostfix enforces zero-startup-intrusion RunManager.IsInProgress guard")
    check("AwaitMainMenuAssetLoaderDrainAsync(__result, 5000)" in cs_bridge,
          "LoadCommonAndMainMenuAssetsPostfix wraps with 5000ms fail-open timeout")
    check("NAssetLoader.Instance" in cs_bridge and "_currentSession" in cs_bridge and "_sessions" in cs_bridge,
          "HasPendingAssetLoaderSessions inspects NAssetLoader.Instance _currentSession and _sessions")

    cs_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    idx_cleanup = cs_duo.find("public static void RunCleanUpPostfix()")
    check(idx_cleanup != -1, "LocalDuoHost.RunCleanUpPostfix found")
    cleanup_slice = cs_duo[idx_cleanup:idx_cleanup + 650] if idx_cleanup != -1 else ""
    check("bool wasHybrid = HybridRoomRoster.HasHybridRealMultiplayerBots();" in cleanup_slice
          and "if (!wasHybrid && ObserverMode.IsObserverOnlyActive()) return;" in cleanup_slice,
          "RunCleanUpPostfix captures wasHybrid before ResetForCleanRunOrMenu and avoids early return on hybrid exit")

    # 3. Strict C# 5 syntax check on modified files
    for p in [REPO / "src" / "HybridMultiplayerHostBridge.cs", REPO / "src" / "LocalDuoHost.cs"]:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        check("?." not in txt and "?[" not in txt and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 4. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5283Runner.cs"
    exe_dll = bin_dir / "Test5283Runner.exe"
    rc_path = bin_dir / "Test5283Runner.runtimeconfig.json"
    cs_path.write_text(CS_RUNNER, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Console.dll", "System.Linq.dll",
        "System.Threading.dll", "System.Threading.Tasks.dll",
        "System.Diagnostics.Debug.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    args = [CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_dll}", f"/r:{REPO_DLL}"]
    for r in refs:
        rp = STS2_DIR / r
        if rp.exists():
            args.append(f"/r:{rp}")
    args.append(str(cs_path))

    comp = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")
    check(comp.returncode == 0, "Offline Test5283Runner compiles cleanly under csc.exe (C# 5)")
    if comp.returncode != 0:
        print(comp.stdout)
        print(comp.stderr)
        return 1

    rc_path.write_text(json.dumps({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
            "rollForward": "LatestMajor"
        }
    }), encoding="utf-8")

    shutil.copy2(REPO_DLL, bin_dir / "AiTeammate.dll")
    run = subprocess.run([
        DOTNET, "exec",
        "--additionalprobingpath", str(STS2_DIR),
        "--additionalprobingpath", str(REPO_DLL.parent),
        str(exe_dll),
    ], cwd=bin_dir, capture_output=True, text=True, encoding="utf-8", errors="replace")
    print(run.stdout)
    if run.stderr:
        print(run.stderr)
    check(run.returncode == 0, "Test5283Runner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
