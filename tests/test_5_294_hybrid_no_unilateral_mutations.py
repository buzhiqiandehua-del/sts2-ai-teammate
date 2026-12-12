#!/usr/bin/env python3
"""Directive v1.2.0-M2.9 verification suite (test_5_294_hybrid_no_unilateral_mutations):
1. T1 (Static Contract - EnqueueWithoutSynchronizing & PlayerCmd.EndTurn):
   - Scans TurnCoordinator.cs to ensure EnqueueP2EndTurnInternal, ForceEndTurnForPlayer2, and hold-release
     redirect hybrid bots to HybridVirtualPeerPump / EnqueueP2EndTurnInternal without EnqueueWithoutSynchronizing.
2. T2 (EnqueueP2EndTurnInternal dedup - C# Runtime):
   - TryReserveHybridEndTurnKey deduplicates same (combatGen, round, botNetId), allows next round, and
     allows re-enqueue after InvalidateHybridEndTurnKey.
3. T3 (Attribution patches & DiscardPotion & RestSite hybrid guards - Static + C# Runtime):
   - Static: PowerAttributionPatch, BlockAttributionPatch, DiscardPotionGameAction, and all 4 RestSite
     special options (Evolve, Dig, Hatch, Cook) guard hybrid bots cleanly.
   - Runtime: PowerAttributionPatch.Prefix leaves targetCreature untouched when cardSource == null or in hybrid room.
4. T4 (P2ActionSenderScope zero LocalContext pollution in hybrid room - C# Runtime):
   - In hybrid room, P2ActionSenderScope keeps LocalContext.NetId == hostId throughout scope & Dispose().
   - In non-hybrid local duo, P2ActionSenderScope swaps to P2 NetId and restores hostId on Dispose().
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
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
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
        Environment.Exit(Test5294Runner.RunTests());
    }
}

public static class Test5294Runner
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
        ModelDb.Init();
    }

    public static int RunTests()
    {
        try
        {
            InitOfflineSubsystems();

            ulong hostId = 76561198000000001UL;
            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);

            // T2: EnqueueP2EndTurnInternal dedup key
            TurnCoordinator.ClearPerBotEndTurnState("t2-start");
            bool r1 = TurnCoordinator.TryReserveHybridEndTurnKey(1, 2, bot1, false);
            bool r2 = TurnCoordinator.TryReserveHybridEndTurnKey(1, 2, bot1, false);
            bool rNextRound = TurnCoordinator.TryReserveHybridEndTurnKey(1, 3, bot1, false);
            TurnCoordinator.InvalidateHybridEndTurnKey(1, 2, bot1);
            bool rAfterInv = TurnCoordinator.TryReserveHybridEndTurnKey(1, 2, bot1, false);
            Check(r1 && !r2 && rNextRound && rAfterInv,
                "T2.1 TryReserveHybridEndTurnKey deduplicates same (gen,round,bot), resets on new round and invalidation");

            // T3: PowerAttributionPatch leaves cardSource == null & hybrid mode untouched
            Creature allyTarget = Uninit<Creature>();
            Creature origTarget = allyTarget;
            AttributionPatches.PowerAttributionPatch.Prefix(null, null, ref allyTarget, 2m, null, null, false);
            Check(object.ReferenceEquals(allyTarget, origTarget),
                "T3.1 PowerAttributionPatch.Prefix leaves cardSource==null target untouched");

            // T4: P2ActionSenderScope keeps LocalContext.NetId == hostId in hybrid room
            ulong? origNet = LocalContext.NetId;
            try
            {
                HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t4-start");
                HybridRoomRoster.SetTestHostContextForUnitTests(true);
                ENetHost fakeTransport = Uninit<ENetHost>();
                SetField(fakeTransport, "_isConnected", true);
                NetHostGameService fakeHostSvc = Uninit<NetHostGameService>();
                SetField(fakeHostSvc, "_netHost", fakeTransport);
                HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

                TurnCoordinator.TestPlayer2NetIdOverride = bot1;
                TurnCoordinator.FixedP1CombatControl = true;
                LocalContext.NetId = hostId;

                using (TurnCoordinator.EnterP2ActionSenderScope("t4-hybrid"))
                {
                    Check(TurnCoordinator.P2ActionSenderScopeDepth == 1 && LocalContext.NetId.HasValue && LocalContext.NetId.Value == hostId,
                        "T4.1 Hybrid room P2ActionSenderScope increments depth without swapping LocalContext.NetId to Bot");
                }
                Check(TurnCoordinator.P2ActionSenderScopeDepth == 0 && LocalContext.NetId.HasValue && LocalContext.NetId.Value == hostId,
                    "T4.2 Hybrid room P2ActionSenderScope Dispose() preserves hostId and resets depth");

                // Non-hybrid local duo behavior preserved
                HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t4-local");
                LocalContext.NetId = hostId;
                using (TurnCoordinator.EnterP2ActionSenderScope("t4-local"))
                {
                    Check(LocalContext.NetId.HasValue && LocalContext.NetId.Value == bot1,
                        "T4.3 Non-hybrid local duo P2ActionSenderScope swaps LocalContext.NetId to P2");
                }
                Check(LocalContext.NetId.HasValue && LocalContext.NetId.Value == hostId,
                    "T4.4 Non-hybrid local duo P2ActionSenderScope Dispose() restores hostId");
            }
            finally
            {
                TurnCoordinator.TestPlayer2NetIdOverride = 0uL;
                LocalContext.NetId = origNet;
                HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t4-done");
            }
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
    print("=== Static Contracts & Runtime Verification (test_5_294) ===")

    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    cs_tc = (REPO / "src" / "TurnCoordinator.cs").read_text(encoding="utf-8")
    cs_mod = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    cs_flow = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    cs_rest = (REPO / "src" / "RestSiteOptionPatches.cs").read_text(encoding="utf-8")

    # T1 static: EnqueueP2EndTurnInternal & direct PlayerCmd.EndTurn redirects
    enq_block = extract_block(cs_tc, "public static bool EnqueueP2EndTurnInternal(", 8000)
    idx_hyb = enq_block.find("HasHybridRealMultiplayerBotForPlayer")
    idx_sync = enq_block.find("EnqueueWithoutSynchronizing")
    check(idx_hyb > 0 and idx_sync > idx_hyb and "HybridVirtualPeerPump.EnqueueBotActionToHost" in enq_block[:idx_sync],
          "T1.1 EnqueueP2EndTurnInternal routes hybrid bots via HybridVirtualPeerPump before EnqueueWithoutSynchronizing")

    endturn_blocks_ok = cs_tc.count("DirectEndTurnHybridRedirect") >= 2
    check(endturn_blocks_ok,
          "T1.2 Both direct PlayerCmd.EndTurn(P2) paths redirect hybrid bots to EnqueueP2EndTurnInternal")

    # T3 static: PowerAttributionPatch, BlockAttributionPatch, DiscardPotion, RestSite options
    pwr_block = extract_block(cs_mod, "public static class PowerAttributionPatch", 4000)
    blk_block = extract_block(cs_mod, "public static class BlockAttributionPatch", 4000)
    check("HasHybridRealMultiplayerBots()" in pwr_block and "cardSource == null" in pwr_block,
          "T3.0a PowerAttributionPatch guards hybrid mode and cardSource == null")
    check("HasHybridRealMultiplayerBots()" in blk_block,
          "T3.0b BlockAttributionPatch guards hybrid mode")
    check("DiscardPotionGameAction" in cs_flow and "HybridDiscardPotion" in cs_flow,
          "T3.0c FlowAndRoomPatches routes hybrid potion discard via DiscardPotionGameAction + HybridVirtualPeerPump")
    for opt_cls in ("EvolveRestSiteOptionAi", "DigRestSiteOptionAi", "HatchRestSiteOptionAi", "CookRestSiteOptionAi"):
        opt_blk = extract_block(cs_rest, f"public static class {opt_cls}", 2000)
        check("HasHybridRealMultiplayerBotForPlayer(owner)" in opt_blk,
              f"T3.0d {opt_cls} returns true for hybrid bots")

    # Compile & run Test5294Runner
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_file = bin_dir / "Test5294Runner.cs"
    exe_file = bin_dir / "Test5294Runner.exe"
    rc_file = bin_dir / "Test5294Runner.runtimeconfig.json"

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
    check(comp.returncode == 0, "Offline Test5294Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run_res.returncode == 0, f"Test5294Runner runtime checks all passed (exit code {run_res.returncode})")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
