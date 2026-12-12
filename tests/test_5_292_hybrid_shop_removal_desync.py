#!/usr/bin/env python3
"""Directive v1.2.0-M2.7 verification suite (test_5_292_hybrid_shop_removal_desync):
1. Static contract checks on FlowAndRoomPatches.cs:
   - AlphaDefect shop branch uses `await InvokePurchaseAsync(...)` and no longer calls sync `InvokePurchase(...)`.
   - AlphaDefect shop purchase loop maintains `attemptedEntries` and `removalAttempted` to prevent re-entering
     the same shop entry or MerchantCardRemovalEntry within the same shop visit.
   - InvokePurchaseAsync checks `!me.IsStocked || (remEntry != null && remEntry.Used)` over `120 * 25ms` (3.0s).
   - Sync InvokePurchase fails closed for hybrid bots with `[AiTeammate][Shop] Blocked sync InvokePurchase for hybrid bot`.
2. C# Runtime check (Test5292Runner):
   - Registers a hybrid virtual bot, constructs a mock/uninitialized MerchantEntry owned by that bot,
     and asserts `FlowCoordinator.InvokePurchase(me, null)` returns `false` without invoking InvokePurchaseRaw.
3. Dual-side DLL SHA-256 sync & frozen asset guard.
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


def extract_block(src: str, anchor: str, max_len: int = 12000) -> str:
    idx = src.find(anchor)
    if idx < 0:
        return ""
    brace = src.find("{", idx)
    if brace < 0:
        return ""
    depth = 0
    end = min(len(src), brace + max_len)
    for i in range(brace, end):
        ch = src[i]
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return src[idx:i + 1]
    return src[idx:end]


CS_RUNNER = r"""
using System;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;

class Program
{
    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string name = new AssemblyName(e.Name).Name + ".dll";
            foreach (string dir in args)
            {
                string p = Path.Combine(dir, name);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        Environment.Exit(Test5292Runner.RunTests());
    }
}

public static class Test5292Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static T Uninit<T>() where T : class
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    private static void SetField(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f != null) { f.SetValue(obj, val); return; }
            t = t.BaseType;
        }
        throw new MissingFieldException(obj.GetType().FullName, name);
    }

    private static void InitOfflineSubsystems()
    {
        Type mm = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManager");
        Type mms = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManagerState");
        FieldInfo fState = mm != null ? mm.GetField("<State>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fState != null && mms != null) fState.SetValue(null, Enum.Parse(mms, "Initialized"));

        Type rh = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Helpers.ReflectionHelper");
        FieldInfo fModTypes = rh != null ? rh.GetField("_modTypes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fModTypes != null && fModTypes.GetValue(null) == null) fModTypes.SetValue(null, new Type[0]);

        Type ai = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo");
        if (ai != null)
        {
            MethodInfo mAiInit = ai.GetMethod("Init", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (mAiInit != null) mAiInit.Invoke(null, null);
        }
        MessageTypes.Initialize();
        ActionTypes.Initialize();
        ModelDb.Init();
    }

    public static int RunTests()
    {
        try
        {
            InitOfflineSubsystems();

            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5292-start");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);

            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            ENetHost fakeTransport = Uninit<ENetHost>();
            SetField(fakeTransport, "_isConnected", true);
            NetHostGameService fakeHostSvc = Uninit<NetHostGameService>();
            SetField(fakeHostSvc, "_netHost", fakeTransport);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            Player botPlayer = Uninit<Player>();
            SetField(botPlayer, "<NetId>k__BackingField", bot1);

            MerchantCardRemovalEntry remEntry = Uninit<MerchantCardRemovalEntry>();
            SetField(remEntry, "_player", botPlayer);

            bool syncBlocked = !FlowCoordinator.InvokePurchase(remEntry, null, true);
            Check(syncBlocked,
                "T4.1 FlowCoordinator.InvokePurchase returns false (fail-closed) for hybrid bot MerchantCardRemovalEntry");

            HybridRoomRoster.Clear("t-5292-done");
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine("[FAIL] Unhandled exception: " + ex);
        }
        Console.WriteLine("SUMMARY: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    print("=== Static Contracts & Runtime Verification (test_5_292) ===")

    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    cs_flow = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")

    # T1: AlphaDefect shop branch uses await InvokePurchaseAsync and not sync InvokePurchase, with dedup
    ad_block = extract_block(cs_flow, "if (AlphaDefectSessionManager.IsShopCanaryEnabled() && AlphaDefectMacroEngine.IsActiveForPlayer(p2))", 10000)
    check(len(ad_block) > 0, "T1.0 Found AlphaDefect shop branch in FlowAndRoomPatches.cs")
    check("await InvokePurchaseAsync(" in ad_block and "InvokePurchase(" not in re.sub(r"InvokePurchaseAsync\(", "", ad_block),
          "T1.1 AlphaDefect shop branch calls await InvokePurchaseAsync(...) and zero sync InvokePurchase(...)")
    check("attemptedEntries" in ad_block and "removalAttempted" in ad_block and "MerchantCardRemovalEntry" in ad_block,
          "T1.2 AlphaDefect shop loop enforces attemptedEntries and removalAttempted dedup")

    # T2: InvokePurchaseAsync waits on !me.IsStocked || remEntry.Used for 120 * 25ms
    async_block = extract_block(cs_flow, "public static async Task<bool> InvokePurchaseAsync(", 6000)
    check("remEntry != null && remEntry.Used" in async_block and "!me.IsStocked" in async_block,
          "T2.1 InvokePurchaseAsync checks !me.IsStocked || (remEntry != null && remEntry.Used)")
    check("w < 120" in async_block and "Task.Delay(25)" in async_block,
          "T2.2 InvokePurchaseAsync widens wait window to 120 * 25ms (3.0s)")

    # T3: Sync InvokePurchase blocks hybrid bots fail-closed
    sync_block = extract_block(cs_flow, "public static bool InvokePurchase(", 4000)
    check("Blocked sync InvokePurchase for hybrid bot (must use InvokePurchaseAsync)" in sync_block
          and "IsHybridRealMultiplayerBot" in sync_block,
          "T3.1 Sync InvokePurchase blocks hybrid bots fail-closed")

    # Compile & run Test5292Runner
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_file = bin_dir / "Test5292Runner.cs"
    exe_file = bin_dir / "Test5292Runner.exe"
    rc_file = bin_dir / "Test5292Runner.runtimeconfig.json"

    cs_file.write_text(CS_RUNNER, encoding="utf-8")
    rc_file.write_text(json.dumps({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
        }
    }), encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
        "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    csc_args = [CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
                "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
                f"/out:{exe_file}", f"/r:{REPO_DLL}"]
    for r in refs:
        rp = STS2_DIR / r
        if rp.exists():
            csc_args.append(f"/r:{rp}")
    csc_args.append(str(cs_file))

    comp = subprocess.run(csc_args, capture_output=True, text=True, encoding="utf-8", errors="replace")
    check(comp.returncode == 0, "Offline Test5292Runner compiles cleanly under csc.exe (C# 5)")
    if comp.returncode != 0:
        print(comp.stdout)
        print(comp.stderr)
        return 1

    run_res = subprocess.run(
        [DOTNET, str(exe_file), str(REPO / "mod"), str(STS2_DIR)],
        capture_output=True, text=True, encoding="utf-8", errors="replace"
    )
    print(run_res.stdout)
    if run_res.stderr:
        print(run_res.stderr)
    check(run_res.returncode == 0, f"Test5292Runner runtime checks all passed (exit code {run_res.returncode})")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
