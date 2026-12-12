#!/usr/bin/env python3
"""Directive v1.2.0-M2.11 verification suite (test_5_296_mainmenu_localduo_button_after_mp):
1. Static contract checks:
   - ObserverMode.DetectRuntime() filters disconnected NetService via cached _netConnectedProps / IsNetObjectConnected.
   - ObserverMode.GetCurrentNetGameTypeSafe() checks rm.NetService.IsConnected.
   - LocalDuoHost.MultiplayerSubmenuReadyPostfix & MultiplayerSubmenuUpdateButtonsPostfix check
     ObserverMode.ObserverOnlyModeRaw instead of ObserverMode.IsObserverOnlyActive().
2. C# Runtime check (Test5296Runner):
   - Disconnected NetHostGameService (_isConnected=false) -> IsNetObjectConnected == false.
   - Connected NetHostGameService (_isConnected=true) -> IsNetObjectConnected == true.
   - Main menu after filtering disconnected NetService exits auto-remote-protection.
"""

from __future__ import annotations

import hashlib
import json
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


def extract_block(src: str, anchor: str, max_len: int = 8000) -> str:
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
using MegaCrit.Sts2.Core.Multiplayer;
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
        Environment.Exit(Test5296Runner.RunTests());
    }
}

public static class Test5296Runner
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

    public static int RunTests()
    {
        try
        {
            ENetHost disconnTransport = Uninit<ENetHost>();
            SetField(disconnTransport, "_isConnected", false);
            NetHostGameService disconnSvc = Uninit<NetHostGameService>();
            SetField(disconnSvc, "_netHost", disconnTransport);

            ENetHost connTransport = Uninit<ENetHost>();
            SetField(connTransport, "_isConnected", true);
            NetHostGameService connSvc = Uninit<NetHostGameService>();
            SetField(connSvc, "_netHost", connTransport);

            Check(!ObserverMode.IsNetObjectConnected(disconnSvc),
                "T2.1 IsNetObjectConnected returns false for disconnected NetHostGameService");
            Check(ObserverMode.IsNetObjectConnected(connSvc),
                "T2.2 IsNetObjectConnected returns true for connected NetHostGameService");

            var mainMenuInfo = new ObserverRuntimeInfo
            {
                HasNetService = false,
                NetGameType = 0,
                IsLocalDuoHostActive = false,
                HasHybridManagedBots = false
            };
            bool observerOnMenu = ObserverMode.IsObserverOnlyActive(new ObserverModeConfig { ObserverOnlyMode = false }, mainMenuInfo);
            Check(!observerOnMenu && !ObserverMode.ObserverOnlyModeRaw,
                "T2.3 Filtered disconnected NetService exits auto-remote-protection on main menu");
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
    print("=== Static Contracts & Runtime Verification (test_5_296) ===")

    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    cs_obs = (REPO / "src" / "ObserverMode.cs").read_text(encoding="utf-8")
    cs_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")

    # T1 static
    detect_blk = extract_block(cs_obs, "public static ObserverRuntimeInfo DetectRuntime()", 5000)
    get_type_blk = extract_block(cs_obs, "internal static MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType GetCurrentNetGameTypeSafe()", 2000)
    check("_netConnectedProps" in cs_obs and "IsNetObjectConnected(net)" in detect_blk,
          "T1.1 ObserverMode.DetectRuntime filters disconnected NetService via cached _netConnectedProps")
    check("rm.NetService.IsConnected" in get_type_blk,
          "T1.2 ObserverMode.GetCurrentNetGameTypeSafe checks rm.NetService.IsConnected")

    ready_blk = extract_block(cs_duo, "public static void MultiplayerSubmenuReadyPostfix(", 1000)
    upd_blk = extract_block(cs_duo, "public static void MultiplayerSubmenuUpdateButtonsPostfix(", 1000)
    check("ObserverMode.ObserverOnlyModeRaw" in ready_blk and "IsObserverOnlyActive" not in ready_blk,
          "T1.3 MultiplayerSubmenuReadyPostfix checks ObserverMode.ObserverOnlyModeRaw")
    check("ObserverMode.ObserverOnlyModeRaw" in upd_blk and "IsObserverOnlyActive" not in upd_blk,
          "T1.4 MultiplayerSubmenuUpdateButtonsPostfix checks ObserverMode.ObserverOnlyModeRaw")

    # Compile & run Test5296Runner
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_file = bin_dir / "Test5296Runner.cs"
    exe_file = bin_dir / "Test5296Runner.exe"
    rc_file = bin_dir / "Test5296Runner.runtimeconfig.json"

    cs_file.write_text(CS_RUNNER, encoding="utf-8")
    rc_file.write_text(json.dumps({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
        }
    }), encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Console.dll",
        "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
        "sts2.dll",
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
    check(comp.returncode == 0, "Offline Test5296Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run_res.returncode == 0, f"Test5296Runner runtime checks all passed (exit code {run_res.returncode})")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
