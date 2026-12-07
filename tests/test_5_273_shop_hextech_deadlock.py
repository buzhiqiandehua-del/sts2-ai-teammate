#!/usr/bin/env python3
"""Directive #5.273 (Root-Fix Shop Hextech / Async Purchase Main-Thread Deadlock):
1. Static audit:
   - Zero '.GetAwaiter().GetResult()' or '.Wait(' in FlowAndRoomPatches.cs & LocalDuoHost.cs.
   - FlowCoordinator defines async Task<bool> InvokePurchaseAsync with 5000ms timeout guard
     and ExecuteP2ShopVisitAsync awaits TryAutoShopP2Async.
   - LocalDuoHost defines ShouldDispatchBridgeReplySynchronously + synchronous fast path when IsExecutingP2AutoShop.
   - Added C# sections strictly C# 5 safe (no '?.', '?[', 'nameof(', 'out var ', 'out _', '$"').
   - Dual-side AiTeammate.dll SHA256 identical.
2. Offline C# deadlock regression simulation (Test5273Runner):
   - Sync InvokePurchase on uncompleted TaskCompletionSource<bool> returns < 100ms without blocking.
   - Sync InvokePurchase on completed Task<bool>(true/false) returns exact Result.
   - InvokePurchaseAsync awaits a TaskCompletionSource<bool> completed 50ms later -> returns true.
   - InvokePurchaseAsync on never-completing TaskCompletionSource<bool> hits timeout (~5s) & returns false cleanly.
   - LocalDuoHost.ShouldDispatchBridgeReplySynchronously(true)==true, (false)==false.
"""

from __future__ import annotations

import hashlib
import json
import re
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_DLL = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core\AiTeammate.dll")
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
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


CS_HARNESS = r"""
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AiTeammate;

public sealed class FakeMerchantInventory { }

public sealed class FakeAsyncShopEntry
{
    private readonly Task<bool> _resultTask;

    public FakeAsyncShopEntry(Task<bool> resultTask)
    {
        _resultTask = resultTask;
    }

    public Task<bool> OnTryPurchaseWrapper(FakeMerchantInventory inv)
    {
        return _resultTask;
    }
}

public sealed class FakeAsyncVoidShopEntry
{
    private readonly Task _task;

    public FakeAsyncVoidShopEntry(Task task)
    {
        _task = task;
    }

    public Task OnTryPurchaseInternal(FakeMerchantInventory inv)
    {
        return _task;
    }
}

public static class Test5273Runner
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
        string modDir = @"F:\dev\AiTeammate\mod";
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
        FakeMerchantInventory inv = new FakeMerchantInventory();

        // 1. Sync InvokePurchase must NEVER block main thread on uncompleted TaskCompletionSource<bool>
        TaskCompletionSource<bool> tcsPending = new TaskCompletionSource<bool>();
        FakeAsyncShopEntry pendingEntry = new FakeAsyncShopEntry(tcsPending.Task);
        Stopwatch sw = Stopwatch.StartNew();
        bool syncPendingRet = FlowCoordinator.InvokePurchase(pendingEntry, inv, true);
        sw.Stop();
        Check(syncPendingRet && sw.ElapsedMilliseconds < 100,
            "Sync InvokePurchase returns immediately (<100ms, got " + sw.ElapsedMilliseconds + "ms) on uncompleted Task<bool>");

        // Uncompleted Task fault observation should not crash
        tcsPending.TrySetException(new InvalidOperationException("simulated late fault"));

        // 2. Sync InvokePurchase on completed Task<bool>(false) & Task<bool>(true)
        bool syncFalseRet = FlowCoordinator.InvokePurchase(new FakeAsyncShopEntry(Task.FromResult(false)), inv, true);
        bool syncTrueRet = FlowCoordinator.InvokePurchase(new FakeAsyncShopEntry(Task.FromResult(true)), inv, true);
        Check(!syncFalseRet && syncTrueRet,
            "Sync InvokePurchase returns exact value when Task<bool> is already completed");

        // 3. Async InvokePurchaseAsync completes properly when background reply resolves at 50ms
        TaskCompletionSource<bool> tcsDelayed = new TaskCompletionSource<bool>();
        ThreadPool.QueueUserWorkItem(delegate(object state)
        {
            Thread.Sleep(50);
            tcsDelayed.TrySetResult(true);
        });
        Stopwatch swAsync = Stopwatch.StartNew();
        bool asyncOk = FlowCoordinator.InvokePurchaseAsync(new FakeAsyncShopEntry(tcsDelayed.Task), inv, true).Result;
        swAsync.Stop();
        Check(asyncOk && swAsync.ElapsedMilliseconds >= 30 && swAsync.ElapsedMilliseconds < 2000,
            "InvokePurchaseAsync awaits delayed Hextech reply (50ms) cleanly and returns true (" + swAsync.ElapsedMilliseconds + "ms)");

        // 4. Async InvokePurchaseAsync on void Task with 50ms delay -> returns true
        TaskCompletionSource<int> tcsDelayedVoid = new TaskCompletionSource<int>();
        ThreadPool.QueueUserWorkItem(delegate(object state)
        {
            Thread.Sleep(50);
            tcsDelayedVoid.TrySetResult(1);
        });
        bool asyncVoidOk = FlowCoordinator.InvokePurchaseAsync(new FakeAsyncVoidShopEntry(tcsDelayedVoid.Task), inv, true).Result;
        Check(asyncVoidOk, "InvokePurchaseAsync handles async Task (non-generic) completion and returns true");

        // 5. Timeout protection when TaskCompletionSource NEVER completes -> exits safely & returns false
        TaskCompletionSource<bool> tcsNever = new TaskCompletionSource<bool>();
        Stopwatch swTimeout = Stopwatch.StartNew();
        bool timeoutRet = FlowCoordinator.InvokePurchaseAsync(new FakeAsyncShopEntry(tcsNever.Task), inv, true).Result;
        swTimeout.Stop();
        Check(!timeoutRet && swTimeout.ElapsedMilliseconds >= 4500 && swTimeout.ElapsedMilliseconds < 8000,
            "InvokePurchaseAsync exits via 5000ms timeout guard and returns false without deadlocking (" + swTimeout.ElapsedMilliseconds + "ms)");

        // 6. LocalDuoHost bridge synchronous dispatch strategy during auto-shop
        Check(LocalDuoHost.ShouldDispatchBridgeReplySynchronously(true)
            && !LocalDuoHost.ShouldDispatchBridgeReplySynchronously(false),
            "ShouldDispatchBridgeReplySynchronously returns true strictly when IsExecutingP2AutoShop is active");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    flow_cs = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8", errors="replace")
    ldh_cs = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8", errors="replace")

    flow_code = strip_comments_and_strings(flow_cs)
    ldh_code = strip_comments_and_strings(ldh_cs)

    check(".GetAwaiter().GetResult()" not in flow_code and ".Wait(" not in flow_code,
          "FlowAndRoomPatches.cs has zero '.GetAwaiter().GetResult()' or '.Wait(' calls")
    check(".GetAwaiter().GetResult()" not in ldh_code and ".Wait(" not in ldh_code,
          "LocalDuoHost.cs has zero '.GetAwaiter().GetResult()' or '.Wait(' calls")

    check("async Task<bool> InvokePurchaseAsync(" in flow_cs and "await TryAutoShopP2Async(" in flow_cs
          and "Task.WhenAny(" in flow_cs and "Task.Delay(5000)" in flow_cs,
          "FlowAndRoomPatches.cs wires InvokePurchaseAsync (5000ms timeout) and awaits TryAutoShopP2Async")

    idx_bridge = ldh_cs.find("ShouldDispatchBridgeReplySynchronously")
    idx_end = ldh_cs.find("public static void BeginRewardsSetPostfix", idx_bridge) if idx_bridge >= 0 else -1
    bridge_slice = strip_comments_and_strings(ldh_cs[idx_bridge:idx_end]) if idx_bridge >= 0 and idx_end > idx_bridge else ""
    idx_inv = flow_cs.find("private static object InvokePurchaseRaw")
    idx_eval_rem = flow_cs.find("public static bool EvaluateShopRemoval", idx_inv) if idx_inv >= 0 else -1
    inv_slice = strip_comments_and_strings(flow_cs[idx_inv:idx_eval_rem]) if idx_inv >= 0 and idx_eval_rem > idx_inv else ""

    for name, sl in (("LocalDuoHost bridge slice", bridge_slice), ("FlowCoordinator InvokePurchase slice", inv_slice)):
        check(len(sl) > 50, f"{name} found")
        for tok in ("?.", "?[", "nameof(", "out var ", "out _", "$\""):
            check(tok not in sl, f"{name} C# 5 safe (no '{tok}')")

    check("ShouldDispatchBridgeReplySynchronously" in ldh_cs and "DispatchBotPlayerChoiceNow" in ldh_cs,
          "LocalDuoHost.cs implements synchronous dispatch path for bridge during P2 AutoShop")

    check(REPO_DLL.exists() and GAME_DLL.exists() and sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
          f"Dual-side AiTeammate.dll SHA256 identical ({GAME_DLL})")

    # Compile & run C# Test5273Runner
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5273Runner.cs"
    exe_path = scratch_bin / "Test5273Runner.exe"
    rc_path = scratch_bin / "Test5273Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Threading.dll", "System.Threading.Tasks.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{REPO_DLL}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    proc = subprocess.run([DOTNET, "exec", str(exe_path)], capture_output=True, text=True, check=False)
    print(proc.stdout)
    if proc.stderr:
        print(proc.stderr)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0, f"C# Test5273Runner exited rc={proc.returncode}")

    print(f"\n[test_5_273_shop_hextech_deadlock] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
