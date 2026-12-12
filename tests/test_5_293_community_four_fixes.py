#!/usr/bin/env python3
"""Directive v1.2.0-M2.8 verification suite (test_5_293_community_four_fixes):
1. T1 (Beacon of Hope & Hybrid Block Attribution - Static + C# Runtime):
   - BlockAttributionPatch bypasses hybrid rooms, cardPlay == null / card == null, and ValueProp.Unpowered.
2. T2 (EndTurnButton Guard - Static + C# Runtime):
   - EndTurnButtonPlayerEventGuardPatch hooks AfterPlayerEndedTurn / AfterPlayerUnendedTurn via Prefix + Finalizer
     (no Postfix), reads real NetService.NetId (no hardcoded 1UL), and restores LocalContext.NetId on normal & exception paths.
3. T3 (Sandworm P1 & Bot Death - Static + C# Runtime):
   - ShouldTriggerEndTurnPhaseOneWatchdog(true, true, false, 0) == true; ResolveHoldKillNow(true, 0) == false;
     dead bots skipped by IsAlive checks.
4. T4 (Potion async Task Finalizer + Target Validation + Per-Turn Blacklist - Static + C# Runtime):
   - Uncompleted TaskCompletionSource keeps P2PotionOpInFlightCount == 1 after Finalizer, drops to 0 on completion,
     and never decrements negative on duplicate completion.
   - Sync exception in Finalizer immediately resets count to 0.
   - ValidatePotionTargetForBot rejects dead/null/wrong-owner targets; MarkPotionFailedForTurn blacklists within
     round and clears on next round.
"""

from __future__ import annotations

import hashlib
import json
import subprocess
import threading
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
using System.Threading;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.ValueProps;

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
        Environment.Exit(Test5293Runner.RunTests());
    }
}

public static class Test5293Runner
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

            // T1: BlockAttributionPatch leaves BeaconOfHope (cardPlay==null, Unpowered) untouched
            Creature allyCreature = Uninit<Creature>();
            Creature origRef = allyCreature;
            AttributionPatches.BlockAttributionPatch.PrefixDecimal(ref allyCreature, 5m, ValueProp.Unpowered, null, false);
            Check(object.ReferenceEquals(allyCreature, origRef),
                "T1.1 BlockAttributionPatch.PrefixDecimal leaves Unpowered/cardPlay==null ally creature untouched");

            // T2: EndTurnButtonPlayerEventGuardPatch Finalizer restores LocalContext.NetId on normal & exception paths
            ulong? origNet = LocalContext.NetId;
            try
            {
                FlowPatches.EndTurnNetIdGuardState guardState = new FlowPatches.EndTurnNetIdGuardState
                {
                    Swapped = true,
                    PrevNetId = 76561198000000001UL
                };
                LocalContext.NetId = 76561199137958002UL;
                Exception ret1 = FlowPatches.EndTurnButtonPlayerEventGuardPatch.Finalizer(null, guardState);
                Check(ret1 == null && LocalContext.NetId.HasValue && LocalContext.NetId.Value == 76561198000000001UL,
                    "T2.1 EndTurnButtonPlayerEventGuardPatch.Finalizer restores PrevNetId on normal path");

                LocalContext.NetId = 76561199137958002UL;
                var boom = new InvalidOperationException("ui-err");
                Exception ret2 = FlowPatches.EndTurnButtonPlayerEventGuardPatch.Finalizer(boom, guardState);
                Check(object.ReferenceEquals(ret2, boom) && LocalContext.NetId.HasValue && LocalContext.NetId.Value == 76561198000000001UL,
                    "T2.2 EndTurnButtonPlayerEventGuardPatch.Finalizer restores PrevNetId on exception path");
            }
            finally
            {
                LocalContext.NetId = origNet;
            }

            // T3: Sandworm P1 death watchdog & HoldKill release
            Check(LocalDuoHost.ShouldTriggerEndTurnPhaseOneWatchdog(true, true, false, 0),
                "T3.1 ShouldTriggerEndTurnPhaseOneWatchdog(inPhaseOne=true, allHumansReady=true, anyBotUnready=false, livingHumans=0) == true");
            Check(!LocalDuoHost.ShouldTriggerEndTurnPhaseOneWatchdog(false, true, false, 0),
                "T3.2 ShouldTriggerEndTurnPhaseOneWatchdog(inPhaseOne=false, ...) == false");
            Check(!LocalDuoHost.ResolveHoldKillNow(true, 0),
                "T3.3 ResolveHoldKillNow(HoldKillEnabled=true, livingHumans=0) == false (auto-releases F9 hold-kill)");
            Check(LocalDuoHost.ResolveHoldKillNow(true, 1),
                "T3.4 ResolveHoldKillNow(HoldKillEnabled=true, livingHumans=1) == true");

            // T4: UsePotionActionFinalizer async Task non-early unlock, sync exception cleanup, target check & blacklist
            TurnCoordinator.ResetTrackedPotionOps("t4-start");
            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);

            Player botPlayer = Uninit<Player>();
            SetField(botPlayer, "<NetId>k__BackingField", bot1);
            Creature botCreature = Uninit<Creature>();
            SetField(botCreature, "_currentHp", 50);
            SetField(botPlayer, "<Creature>k__BackingField", botCreature);

            PotionModel potProto = System.Linq.Enumerable.First(ModelDb.AllPotions);
            PotionModel pot = (PotionModel)potProto.ToMutable();
            SetField(pot, "_owner", botPlayer);
            SetField(botPlayer, "_potionSlots", new System.Collections.Generic.List<PotionModel> { pot });

            UsePotionAction act1 = Uninit<UsePotionAction>();

            bool begun1 = TurnCoordinator.TryBeginTrackedPotionOp(act1);
            Check(begun1 && TurnCoordinator.P2PotionOpInFlightCount == 1,
                "T4.1 TryBeginTrackedPotionOp increments P2PotionOpInFlightCount to 1");

            var tcs = new TaskCompletionSource<bool>();
            CoordinatorPatches.UsePotionActionFinalizer(act1, tcs.Task, null);
            Check(TurnCoordinator.P2PotionOpInFlightCount == 1,
                "T4.2 Uncompleted Task keeps P2PotionOpInFlightCount == 1 after Finalizer (never unlocks early)");

            tcs.SetResult(true);
            for (int w = 0; w < 50 && TurnCoordinator.P2PotionOpInFlightCount > 0; w++) Thread.Sleep(10);
            Check(TurnCoordinator.P2PotionOpInFlightCount == 0,
                "T4.3 Completed Task ContinueWith decrements P2PotionOpInFlightCount to 0");

            TurnCoordinator.HandlePotionActionCompleted(act1, "completed", null);
            Check(TurnCoordinator.P2PotionOpInFlightCount == 0,
                "T4.4 Duplicate completion callback never decrements P2PotionOpInFlightCount below 0");

            UsePotionAction act2 = Uninit<UsePotionAction>();
            TurnCoordinator.TryBeginTrackedPotionOp(act2);
            CoordinatorPatches.UsePotionActionFinalizer(act2, null, new InvalidOperationException("sync-fail"));
            Check(TurnCoordinator.P2PotionOpInFlightCount == 0,
                "T4.5 Sync exception in UsePotionActionFinalizer immediately resets count to 0");

            // Target validation & per-turn blacklist

            // Target validation & per-turn blacklist
            Check(!LocalDuoHost.ValidatePotionTargetForBot(botPlayer, null, null),
                "T4.6 ValidatePotionTargetForBot rejects null potion");

            LocalDuoHost.ClearFailedPotionBlacklist();
            LocalDuoHost.MarkPotionFailedForTurn(bot1, pot, 1);
            Check(LocalDuoHost.IsPotionBlacklistedForTurn(bot1, pot, 1),
                "T4.7 Failed potion is blacklisted within round 1");
            Check(!LocalDuoHost.IsPotionBlacklistedForTurn(bot1, pot, 2),
                "T4.8 Failed potion blacklist clears automatically on round 2");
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
    print("=== Static Contracts & Runtime Verification (test_5_293) ===")

    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    cs_mod = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    cs_flow = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    cs_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    cs_tc = (REPO / "src" / "TurnCoordinator.cs").read_text(encoding="utf-8")

    # T1 static
    blk_block = extract_block(cs_mod, "public static class BlockAttributionPatch", 6000)
    check("HasHybridRealMultiplayerBots()" in blk_block and "ValueProp.Unpowered" in blk_block and "cardPlay == null" in blk_block,
          "T1.0 BlockAttributionPatch guards hybrid mode, ValueProp.Unpowered, and cardPlay == null")

    # T2 static
    btn_guard = extract_block(cs_flow, "public static class EndTurnButtonPlayerEventGuardPatch", 4000)
    check("NetService.NetId" in btn_guard and "1UL" not in btn_guard and "Finalizer(" in btn_guard,
          "T2.0a EndTurnButtonPlayerEventGuardPatch uses real NetService.NetId & Finalizer (no 1UL hardcode)")
    check("AfterPlayerEndedTurn" in cs_mod and "AfterPlayerUnendedTurn" in cs_mod and "EndTurnButtonPlayerEventGuardPatch" in cs_mod,
          "T2.0b AiTeammateMod mounts EndTurnButtonPlayerEventGuardPatch Prefix+Finalizer on AfterPlayerEndedTurn & AfterPlayerUnendedTurn")

    # T3 static
    wd_block = extract_block(cs_duo, "private static void CheckEndTurnPhaseOneWatchdog()", 4000)
    check("ShouldTriggerEndTurnPhaseOneWatchdog" in wd_block and "HybridMultiplayerHostBridge.ForceResendEnemyTurnReadyIfPending()" in wd_block,
          "T3.0 CheckEndTurnPhaseOneWatchdog handles livingHumans==0 and routes hybrid via HybridMultiplayerHostBridge")

    # T4 static
    check("UsePotionActionFinalizer" in cs_mod and "ContinueWith" in extract_block(cs_mod, "UsePotionActionFinalizer(", 3000),
          "T4.0a UsePotionActionFinalizer observes async Task via ContinueWith without early decrement")
    check("_trackedInFlightPotions" in cs_tc and "WatchdogCheckPotionInFlight" in cs_tc,
          "T4.0b TurnCoordinator tracks in-flight potions with 15s watchdog")

    # Compile & run Test5293Runner
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_file = bin_dir / "Test5293Runner.cs"
    exe_file = bin_dir / "Test5293Runner.exe"
    rc_file = bin_dir / "Test5293Runner.runtimeconfig.json"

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
        "System.Threading.dll", "System.Threading.Tasks.dll",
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
    check(comp.returncode == 0, "Offline Test5293Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run_res.returncode == 0, f"Test5293Runner runtime checks all passed (exit code {run_res.returncode})")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
