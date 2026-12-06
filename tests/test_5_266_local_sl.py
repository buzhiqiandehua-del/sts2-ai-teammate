#!/usr/bin/env python3
"""Directive #5.266 (Built-in Local Restart Room / Combat SL + #5.265 QuickLink Tunnel Cleanup):
1. Mode isolation:
   - Vanilla singleplayer, real remote multiplayer, observer mode, headless mode, 3rd-party
     multi-control, and non-run menu states all return CanShowOrTrigger == false and reject OnClick
     + TryTriggerLocalRoomRestartSL.
2. Two-step confirm & anti-spam locks:
   - Single click enters ArmedConfirm ("确认重开本房? (再点)"), auto-resets to Idle after 2.5s.
   - 2nd click without valid save returns "无可用入口存档" without locking and resets after 2.0s.
   - 2nd click with valid save enters Reloading lock ("正在重开本房...", Disabled=true), rejects
     spam clicks, and auto-unlocks after 15.0s timeout.
3. Generation & state reset:
   - ReloadGenerationWatchdog5_262.ForceBumpForLocalReload increments RunGen/RoomGen/CombatGen &
     PurgeCount, invalidates stale tokens, and resets HumanFirstTurnGate waiting state.
4. Static cleanup & safety audit:
   - ModCompatModalAndVoteGuard.cs and LocalDuoHost.cs contain ZERO QLNKv001 /
     TryHandleReactionTunnelMessage / TryHandleRawHostControlPacket references.
   - TryTriggerLocalRoomRestartSL never calls SaveRun(.
   - test_5_265_tunnel_vote.py is removed.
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
using System.IO;
using System.Reflection;
using AiTeammate;

public static class Test5266Runner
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
        // 1. Strict mode isolation
        bool allowLocalRun = LocalRoomRestartSlController.CanShowOrTrigger(true, false, false, false, true);
        bool denyVanillaSp = LocalRoomRestartSlController.CanShowOrTrigger(false, false, false, false, true);
        bool denyRemoteMp = LocalRoomRestartSlController.CanShowOrTrigger(false, true, false, false, true);
        bool denyObserver = LocalRoomRestartSlController.CanShowOrTrigger(true, true, false, false, true);
        bool denyHeadless = LocalRoomRestartSlController.CanShowOrTrigger(true, false, true, false, true);
        bool denyThirdParty = LocalRoomRestartSlController.CanShowOrTrigger(true, false, false, true, true);
        bool denyNotInRun = LocalRoomRestartSlController.CanShowOrTrigger(true, false, false, false, false);
        Check(allowLocalRun && !denyVanillaSp && !denyRemoteMp && !denyObserver && !denyHeadless && !denyThirdParty && !denyNotInRun,
            "CanShowOrTrigger strictly allows only active non-observer/non-headless/non-3p LocalDuo run");

        LocalRoomRestartSlController.ResetForTests();
        string msg;
        bool trigger;
        bool rejectedClick = LocalRoomRestartSlController.OnClick(10.0, false, true, out msg, out trigger);
        string liveFailReason;
        bool liveTriggerRejected = LocalDuoHost.TryTriggerLocalRoomRestartSL(out liveFailReason);
        Check(!rejectedClick && !trigger && !liveTriggerRejected && !string.IsNullOrEmpty(liveFailReason),
            "Disallowed mode rejects OnClick and TryTriggerLocalRoomRestartSL cleanly (" + liveFailReason + ")");

        // 2. Two-step confirmation & 2.5s timeout reset
        LocalRoomRestartSlController.ResetForTests();
        bool click1 = LocalRoomRestartSlController.OnClick(100.0, true, true, out msg, out trigger);
        Check(click1 && !trigger
            && LocalRoomRestartSlController.State == LocalSlState.ArmedConfirm
            && msg == "确认重开本房? (再点)",
            "1st click enters ArmedConfirm without triggering SL");

        bool expiredConfirm = LocalRoomRestartSlController.Refresh(102.6);
        Check(expiredConfirm
            && LocalRoomRestartSlController.State == LocalSlState.Idle
            && LocalRoomRestartSlController.GetButtonText(102.6) == "重开本房 (SL)",
            "ArmedConfirm auto-resets to Idle past 2.5s window");

        // 3. 2nd click without valid save -> temporary notice without locking
        LocalRoomRestartSlController.OnClick(200.0, true, false, out msg, out trigger);
        bool clickNoSave = LocalRoomRestartSlController.OnClick(201.0, true, false, out msg, out trigger);
        Check(!clickNoSave && !trigger
            && LocalRoomRestartSlController.State == LocalSlState.NoSaveNotice
            && msg == "无可用入口存档"
            && !LocalRoomRestartSlController.IsButtonDisabled(201.0),
            "2nd click without save surfaces NoSaveNotice without locking");

        bool expiredNoSave = LocalRoomRestartSlController.Refresh(203.1);
        Check(expiredNoSave && LocalRoomRestartSlController.State == LocalSlState.Idle,
            "NoSaveNotice auto-resets to Idle after 2.0s");

        // 4. 2nd click with valid save -> Reloading lock, anti-spam, 15s auto-unlock
        LocalRoomRestartSlController.OnClick(300.0, true, true, out msg, out trigger);
        bool clickConfirm = LocalRoomRestartSlController.OnClick(301.2, true, true, out msg, out trigger);
        bool spamTrigger;
        string spamMsg;
        bool spamLocked = LocalRoomRestartSlController.OnClick(301.5, true, true, out spamMsg, out spamTrigger);
        Check(clickConfirm && trigger
            && LocalRoomRestartSlController.State == LocalSlState.Reloading
            && LocalRoomRestartSlController.IsButtonDisabled(301.2)
            && LocalRoomRestartSlController.GetButtonText(301.2) == "正在重开本房..."
            && !spamLocked && !spamTrigger,
            "2nd click with save triggers Reloading lock and rejects spam clicks");

        bool stillLockedAt14s = LocalRoomRestartSlController.Refresh(315.5);
        bool unlockedAfter15s = LocalRoomRestartSlController.Refresh(316.3);
        Check(!stillLockedAt14s && unlockedAfter15s
            && LocalRoomRestartSlController.State == LocalSlState.Idle
            && !LocalRoomRestartSlController.IsButtonDisabled(316.3),
            "Reloading lock stays active before 15.0s and auto-unlocks past 15.0s");

        // 5. ForceBumpForLocalReload invalidates tokens & resets HumanFirstTurnGate
        ReloadGenerationWatchdog5_262.ResetForTests();
        HumanFirstTurnGate.ResetAll("unit-setup");
        HumanFirstTurnGate.Evaluate(true, false, true, true, 1, ReloadGenerationWatchdog5_262.CombatGen, true, false);
        Check(HumanFirstTurnGate.IsWaitingForP1, "Setup: HumanFirstTurnGate waiting for P1");

        int oldRun = ReloadGenerationWatchdog5_262.RunGen;
        int oldRoom = ReloadGenerationWatchdog5_262.RoomGen;
        int oldCombat = ReloadGenerationWatchdog5_262.CombatGen;
        int oldPurge = ReloadGenerationWatchdog5_262.PurgeCount;
        ReloadGenerationWatchdog5_262.ForceBumpForLocalReload("test-local-sl", true);

        Check(ReloadGenerationWatchdog5_262.RunGen > oldRun
            && ReloadGenerationWatchdog5_262.RoomGen > oldRoom
            && ReloadGenerationWatchdog5_262.CombatGen > oldCombat
            && ReloadGenerationWatchdog5_262.PurgeCount > oldPurge
            && !ReloadGenerationWatchdog5_262.IsTokenCurrent(oldRun, oldRoom, oldCombat)
            && !ReloadGenerationWatchdog5_262.IsCombatGenCurrent(oldCombat)
            && !HumanFirstTurnGate.IsWaitingForP1,
            "ForceBumpForLocalReload increments all gens + PurgeCount, invalidates old tokens, and resets HumanFirstTurnGate");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    guard_cs = (REPO / "src" / "ModCompatModalAndVoteGuard.cs").read_text(encoding="utf-8", errors="replace")
    ldh_cs = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8", errors="replace")
    ui_cs = (REPO / "src" / "AiTeammateUiOverlays.cs").read_text(encoding="utf-8", errors="replace")
    sl_cs = (REPO / "src" / "LocalRoomRestartSlController.cs").read_text(encoding="utf-8", errors="replace")
    wd_cs = (REPO / "src" / "ReloadGenerationWatchdog5_262.cs").read_text(encoding="utf-8", errors="replace")

    for forbidden in ("QLNKv001", "TryHandleReactionTunnelMessage", "TryHandleRawHostControlPacket"):
        check(forbidden not in guard_cs and forbidden not in ldh_cs,
              f"Cleanup verified: '{forbidden}' removed from ModCompatModalAndVoteGuard.cs & LocalDuoHost.cs")

    check(not (REPO / "tests" / "test_5_265_tunnel_vote.py").exists(),
          "Obsolete QuickLink tunnel test tests/test_5_265_tunnel_vote.py removed")

    idx_trig = ldh_cs.find("bool TryTriggerLocalRoomRestartSL(")
    idx_tick = ldh_cs.find("void TickLocalRoomRestartSl(")
    trig_slice = ldh_cs[idx_trig:idx_tick] if (idx_trig >= 0 and idx_tick > idx_trig) else ""
    trig_code_lines = [ln for ln in trig_slice.splitlines() if not ln.lstrip().startswith("//")]
    trig_code_only = "\n".join(trig_code_lines)
    check("SaveRun(" not in trig_code_only and "ReturnToMainMenu()" in trig_code_only,
          "TryTriggerLocalRoomRestartSL never calls SaveRun() and triggers ReturnToMainMenu()")

    check("_btnLocalRoomRestart" in ui_cs and "CanShowLocalRoomRestartUi()" in ui_cs and "hotkey_local_sl" not in ui_cs,
          "AiTeammateUiOverlays wires _btnLocalRoomRestart to CanShowLocalRoomRestartUi() without hotkey")
    check("CanShowOrTrigger" in sl_cs and "ForceBumpForLocalReload" in wd_cs,
          "LocalRoomRestartSlController & Watchdog ForceBumpForLocalReload present")

    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5266Runner.cs"
    exe_path = scratch_bin / "Test5266Runner.exe"
    rc_path = scratch_bin / "Test5266Runner.runtimeconfig.json"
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
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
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
    check(proc.returncode == 0, f"C# Test5266Runner exited rc={proc.returncode}")

    print(f"\n[test_5_266_local_sl] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
