#!/usr/bin/env python3
"""Directive v1.2.0-M2.10 verification suite (test_5_295_hybrid_undo_endturn_owner_fix):
1. T1 (ActionQueueOwnerPatch.Prefix full hybrid bot gate - Static + C# Runtime):
   - Intercepts non-covered hybrid bot GameAction BEFORE Covered(action) whitelist and routes
     via HybridVirtualPeerPump.EnqueueBotActionToHost + return false; passes through Host & remote humans.
2. T2 (Explicit redirect + in-flight UndoEndTurn dedup - Static + C# Runtime):
   - TryAutoUndoEndTurnForBots & TryP1EmergencyPotionRescueForBots route hybrid bots via
     HybridVirtualPeerPump without swapping LocalContext.NetId, with (combatGen, round, botNetId) dedup.
3. T3 (NetUndoEndPlayerTurnAction wire roundtrip - C# Runtime):
   - PacketWriter -> PacketReader roundtrip via HybridVirtualPeerPump preserves senderId == botNetId
     and NetUndoEndPlayerTurnAction payload.
4. T4 (CombatCard cross-type contamination guard - Static + C# Runtime):
   - IsStaleCombatCardChoiceOutsideCombat flags CombatCard entries outside combat; TurnCoordinator
     clears P2PendingChoices on SetUpCombat/CombatStart/ResetForNewRun.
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
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;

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
        Environment.Exit(Test5295Runner.RunTests());
    }
}

public static class Test5295Runner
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

            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);

            // T1: ShouldInterceptNonCoveredHybridBotAction
            Check(ActionQueueOwnerPatch.ShouldInterceptNonCoveredHybridBotAction(false, true, true, false),
                "T1.1 ShouldInterceptNonCoveredHybridBotAction intercepts non-covered hybrid bot GameAction");
            Check(!ActionQueueOwnerPatch.ShouldInterceptNonCoveredHybridBotAction(false, true, false, false),
                "T1.2 ShouldInterceptNonCoveredHybridBotAction passes through Host & remote human actions");
            Check(!ActionQueueOwnerPatch.ShouldInterceptNonCoveredHybridBotAction(false, true, true, true),
                "T1.3 ShouldInterceptNonCoveredHybridBotAction lets Covered(action) proceed to combat gate");

            // T2: UndoEndTurn in-flight dedup
            LocalDuoHost.ClearAllHybridUndoEndTurnKeys();
            bool u1 = LocalDuoHost.TryReserveHybridUndoEndTurnKey(1, 3, bot1);
            bool u2 = LocalDuoHost.TryReserveHybridUndoEndTurnKey(1, 3, bot1);
            LocalDuoHost.ClearHybridUndoEndTurnKeyForBot(bot1);
            bool u3 = LocalDuoHost.TryReserveHybridUndoEndTurnKey(1, 3, bot1);
            Check(u1 && !u2 && u3,
                "T2.1 TryReserveHybridUndoEndTurnKey deduplicates same (gen,round,bot) and resets when bot unreadies");
            LocalDuoHost.ClearAllHybridUndoEndTurnKeys();

            // T3: NetUndoEndPlayerTurnAction wire roundtrip via HybridVirtualPeerPump
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t3-start");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            ENetHost fakeTransport = Uninit<ENetHost>();
            SetField(fakeTransport, "_isConnected", true);
            NetHostGameService fakeHostSvc = Uninit<NetHostGameService>();
            SetField(fakeHostSvc, "_netHost", fakeTransport);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            var undoMsg = new RequestEnqueueActionMessage
            {
                action = new NetUndoEndPlayerTurnAction(),
                location = new RunLocation(0, new MapCoord(2, 1), 0)
            };
            bool sent = HybridVirtualPeerPump.EnqueueBotMessageToHost(fakeHostSvc, bot1, undoMsg, "HybridUndoEndTurn");
            var q = HybridVirtualPeerPump.SnapshotPendingPacketsForTests();
            Check(sent && q.Count == 1, "T3.1 HybridVirtualPeerPump enqueues RequestEnqueueActionMessage(NetUndoEndPlayerTurnAction)");

            PacketReader reader = new PacketReader();
            reader.Reset(q[0].PacketBytes);
            int msgId = (int)reader.ReadByte(8);
            ulong sender = reader.ReadULong(64);
            var dec = new RequestEnqueueActionMessage();
            dec.Deserialize(reader);
            Check(sender == bot1 && dec.action is NetUndoEndPlayerTurnAction,
                "T3.2 Decoded wire packet preserves senderId=bot1 and NetUndoEndPlayerTurnAction");
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t3-done");

            // T4: CombatCard cross-type contamination guard
            Check(LocalDuoHost.IsStaleCombatCardChoiceOutsideCombat(true, PlayerChoiceType.CombatCard, false, false, false),
                "T4.1 IsStaleCombatCardChoiceOutsideCombat detects stale CombatCard outside combat");
            Check(!LocalDuoHost.IsStaleCombatCardChoiceOutsideCombat(true, PlayerChoiceType.CombatCard, false, true, false),
                "T4.2 IsStaleCombatCardChoiceOutsideCombat allows CombatCard inside combat");
            Check(!LocalDuoHost.IsStaleCombatCardChoiceOutsideCombat(true, PlayerChoiceType.Index, false, false, false),
                "T4.3 IsStaleCombatCardChoiceOutsideCombat allows Index choices outside combat");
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
    print("=== Static Contracts & Runtime Verification (test_5_295) ===")

    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    cs_mod = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    cs_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    cs_tc = (REPO / "src" / "TurnCoordinator.cs").read_text(encoding="utf-8")

    # T1 static
    prefix_block = extract_block(cs_mod, "public static bool Prefix(object __instance, MegaCrit.Sts2.Core.GameActions.GameAction action)", 6000)
    idx_guard = prefix_block.find("ShouldInterceptNonCoveredHybridBotAction(")
    idx_cov = prefix_block.find("if (!Covered(action)) return true;")
    check(idx_guard > 0 and idx_cov > idx_guard and "HybridVirtualPeerPump.EnqueueBotActionToHost(" in prefix_block[:idx_cov],
          "T1.0 ActionQueueOwnerPatch.Prefix intercepts non-covered hybrid bot GameActions BEFORE Covered(action)")

    # T2 static
    auto_undo = extract_block(cs_duo, "private static bool TryAutoUndoEndTurnForBots(", 7000)
    rescue_undo = extract_block(cs_duo, "private static bool TryP1EmergencyPotionRescueForBots(", 5000)
    check("TryReserveHybridUndoEndTurnKey(" in auto_undo and "HybridVirtualPeerPump.EnqueueBotActionToHost(" in auto_undo,
          "T2.0a TryAutoUndoEndTurnForBots routes hybrid bots via HybridVirtualPeerPump with in-flight dedup")
    check("TryReserveHybridUndoEndTurnKey(" in rescue_undo and "HybridVirtualPeerPump.EnqueueBotActionToHost(" in rescue_undo,
          "T2.0b TryP1EmergencyPotionRescueForBots routes hybrid bots via HybridVirtualPeerPump with in-flight dedup")

    # T4 static
    check("ClearP2PendingChoices(source);" in cs_tc and "IsStaleCombatCardChoiceOutsideCombat" in cs_duo,
          "T4.0 Combat transitions clear P2PendingChoices and WaitForRemoteChoice guards stale CombatCard")

    # Compile & run Test5295Runner
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_file = bin_dir / "Test5295Runner.cs"
    exe_file = bin_dir / "Test5295Runner.exe"
    rc_file = bin_dir / "Test5295Runner.runtimeconfig.json"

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
    check(comp.returncode == 0, "Offline Test5295Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run_res.returncode == 0, f"Test5295Runner runtime checks all passed (exit code {run_res.returncode})")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
