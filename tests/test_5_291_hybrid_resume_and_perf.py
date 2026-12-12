#!/usr/bin/env python3
"""Directive v1.2.0-M2.6 verification suite (test_5_291_hybrid_resume_and_perf):
1. T1 (Resume after PlayerChoice + multi-choice same action - Static + C# Runtime):
   - Verifies AiTeammateMod.cs hooks WaitForActionToResumeExecutingAfterPlayerChoice
     and ActionQueueSynchronizer.ResumeActionAfterPlayerChoice via HybridActionResumeAfterChoicePatch.
   - C# Runtime simulates Pause #1 -> Resume -> Cleanup -> Pause #2 on the same actionId:
     asserts Pause #1 enqueues RequestResumeActionAfterPlayerChoiceMessage, duplicate call before
     cleanup is deduped, ResumeAfterChoicePostfix clears in-flight state, and Pause #2 enqueues again.
2. T2 (MendRestSiteOption hybrid bridge + human passthrough - Static Contract):
   - Verifies RestSiteOptionPatches.cs wires HybridCardSelectBridge.TryPassThrough with
     PlayerChoiceResult.FromPlayerId, guards human pass-through, and mounts CleanupPostfix.
3. T3 (Weight Reload() idempotency - C# Runtime):
   - Calls CombatCrossAttnReranker5_226.Reload(path) and CrossAttnDraftEvaluator5_208.Reload(path)
     twice on unmodified files, asserting DiskReloadCountForTests increments only on the 1st call.
4. T4 (Hybrid beam budget & inner-loop timeout - Static + C# Runtime):
   - Asserts P2DecisionEngine.GetEffectiveBeamTimeBudgetMs() == 60.0 in hybrid rooms and
     preserves non-hybrid 90.0/35.0; static check confirms inner-loop Stopwatch early-exit.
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


CS_RUNNER = r"""
using System;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.GameActions;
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
        Environment.Exit(Test5291Runner.RunTests(args[0]));
    }
}

public static class Test5291Runner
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

    public static int RunTests(string modDir)
    {
        try
        {
            InitOfflineSubsystems();

            // T1: HybridActionResumeAfterChoicePatch multi-choice lifecycle
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5291-start");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);

            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            ENetHost fakeTransport = Uninit<ENetHost>();
            SetField(fakeTransport, "_isConnected", true);
            NetHostGameService fakeHostSvc = Uninit<NetHostGameService>();
            SetField(fakeHostSvc, "_netHost", fakeTransport);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            bool pass1 = HybridActionResumeAfterChoicePatch.WaitForResumeCore(bot1, 42u, "PlayCardAction");
            Check(pass1 && HybridVirtualPeerPump.PendingCount == 1 && HybridActionResumeAfterChoicePatch.InFlightCountForTests == 1,
                "T1.1 First WaitForResumeCore enqueues RequestResumeActionAfterPlayerChoiceMessage (pending=1, inFlight=1)");

            bool passDup = HybridActionResumeAfterChoicePatch.WaitForResumeCore(bot1, 42u, "PlayCardAction");
            Check(passDup && HybridVirtualPeerPump.PendingCount == 1 && HybridActionResumeAfterChoicePatch.InFlightCountForTests == 1,
                "T1.2 Duplicate WaitForResumeCore before cleanup is deduped (pending=1)");

            HybridActionResumeAfterChoicePatch.ResumeAfterChoicePostfix(42u);
            Check(HybridActionResumeAfterChoicePatch.InFlightCountForTests == 0,
                "T1.3 ResumeAfterChoicePostfix removes actionId=42 from in-flight set");

            bool pass2 = HybridActionResumeAfterChoicePatch.WaitForResumeCore(bot1, 42u, "PlayCardAction");
            Check(pass2 && HybridVirtualPeerPump.PendingCount == 2 && HybridActionResumeAfterChoicePatch.InFlightCountForTests == 1,
                "T1.4 Second WaitForResumeCore on same actionId=42 succeeds for multi-choice action (pending=2)");

            // T4: Hybrid room budget == 60ms vs non-hybrid == 90ms/35ms
            double hybridBudget = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
            Check(Math.Abs(hybridBudget - 60.0) < 0.001,
                "T4.1 Hybrid room GetEffectiveBeamTimeBudgetMs() == 60.0 (got " + hybridBudget + ")");

            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5291-budget-check");
            double nonHybridBudget = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
            Check(Math.Abs(nonHybridBudget - 90.0) < 0.001 || Math.Abs(nonHybridBudget - 35.0) < 0.001,
                "T4.2 Non-hybrid GetEffectiveBeamTimeBudgetMs() preserves 90.0/35.0 (got " + nonHybridBudget + ")");

            // T3: Weight Reload() idempotency
            string combatAttnPath = Path.Combine(modDir, "combat_cross_attn_weights.json");
            string draftAttnPath = Path.Combine(modDir, "cross_attn_draft_weights.json");

            int cBefore = CombatCrossAttnReranker5_226.DiskReloadCountForTests;
            bool cOk1 = CombatCrossAttnReranker5_226.Reload(combatAttnPath);
            int cAfter1 = CombatCrossAttnReranker5_226.DiskReloadCountForTests;
            bool cOk2 = CombatCrossAttnReranker5_226.Reload(combatAttnPath);
            int cAfter2 = CombatCrossAttnReranker5_226.DiskReloadCountForTests;
            Check(cOk1 && cOk2 && cAfter1 == cBefore + 1 && cAfter2 == cAfter1,
                "T3.1 CombatCrossAttnReranker5_226.Reload() skips duplicate disk read on 2nd call");

            int dBefore = CrossAttnDraftEvaluator5_208.DiskReloadCountForTests;
            bool dOk1 = CrossAttnDraftEvaluator5_208.Reload(draftAttnPath);
            int dAfter1 = CrossAttnDraftEvaluator5_208.DiskReloadCountForTests;
            bool dOk2 = CrossAttnDraftEvaluator5_208.Reload(draftAttnPath);
            int dAfter2 = CrossAttnDraftEvaluator5_208.DiskReloadCountForTests;
            Check(dOk1 && dOk2 && dAfter1 == dBefore + 1 && dAfter2 == dAfter1,
                "T3.2 CrossAttnDraftEvaluator5_208.Reload() skips duplicate disk read on 2nd call");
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
    print("=== Static Contracts & Runtime Verification (test_5_291) ===")

    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    cs_mod = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    cs_bridge = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    cs_rest = (REPO / "src" / "RestSiteOptionPatches.cs").read_text(encoding="utf-8")
    cs_engine = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8")

    # T1 static
    check("WaitForActionToResumeExecutingAfterPlayerChoice" in cs_mod and "HybridActionResumeAfterChoicePatch" in cs_mod,
          "T1.0a AiTeammateMod mounts HybridActionResumeAfterChoicePatch on WaitForActionToResumeExecutingAfterPlayerChoice")
    check("ResumeActionAfterPlayerChoice" in cs_mod and "ResumeAfterChoicePostfix" in cs_mod,
          "T1.0b AiTeammateMod mounts ResumeAfterChoicePostfix on ActionQueueSynchronizer.ResumeActionAfterPlayerChoice")
    check("_inFlightResumeActionIds" in cs_bridge and "RequestResumeActionAfterPlayerChoiceMessage" in cs_bridge,
          "T1.0c HybridActionResumeAfterChoicePatch uses _inFlightResumeActionIds & RequestResumeActionAfterPlayerChoiceMessage")

    # T2 static
    check("HybridCardSelectBridge.TryPassThrough" in cs_rest and "PlayerChoiceResult.FromPlayerId" in cs_rest,
          "T2.1 MendRestSiteOptionAutoTarget routes hybrid bots via HybridCardSelectBridge.TryPassThrough + FromPlayerId")
    check("LocalSquadManager5_209.IsAiBot" in cs_rest,
          "T2.2 MendRestSiteOptionAutoTarget passes through non-bot human players")
    check("CleanupPostfix" in cs_rest and "CleanupIfSyncCompleted" in cs_rest,
          "T2.3 MendRestSiteOption.OnSelect mounts CleanupPostfix -> CleanupIfSyncCompleted")

    # T4 static
    check("((ci + 1) & 15) == 0" in cs_engine and "(nodesEvaluated & 15) == 0" in cs_engine,
          "T4.0a P2DecisionEngine has inner-loop Stopwatch early-exit checks every 16 iterations")
    check("beamBudgetStartMs" not in cs_engine,
          "T4.0b P2DecisionEngine no longer resets beam budget after depth == 0")

    # Compile & run Test5291Runner
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_file = bin_dir / "Test5291Runner.cs"
    exe_file = bin_dir / "Test5291Runner.exe"
    rc_file = bin_dir / "Test5291Runner.runtimeconfig.json"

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
    check(comp.returncode == 0, "Offline Test5291Runner compiles cleanly under csc.exe (C# 5)")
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
    check(run_res.returncode == 0, f"Test5291Runner runtime checks all passed (exit code {run_res.returncode})")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
