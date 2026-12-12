#!/usr/bin/env python3
"""Directive v1.2.0-M2.5 verification suite (test_5_290_hybrid_choice_and_location_fix):
1. T1 (Static Contract - Full Harmony Target Scan):
   - Scans AiTeammateMod.cs & FlowAndRoomPatches.cs for all CardSelectCmd / RelicSelectCmd
     Harmony Prefix hooks (excluding ShouldSelectLocalCard & CardSelectCmdProbePatch),
     asserting 100% route via HybridCardSelectBridge.TryPassThrough and pass through
     for non-bot players (!LocalSquadManager5_209.IsAiBot(player)).
   - Asserts RelicSelectCmd.FromChooseARelicScreen mounts CardSelectHybridCleanupPatch.Postfix.
2. T2 (RunLocation roomId regression - Static + C# Runtime):
   - Asserts GetSafeStateRunLocation() and GetSafeCurrentRunLocation() use rs.RunLocation
     and no longer construct `new RunLocation(..., null)`.
   - C# Runtime asserts IsRunLocationSettledForRoomAction(false, loc(0,(6,1),0), loc(0,(6,1),0)) == true
     and loc(0,(6,1),0) vs loc(0,(6,1),null) == false.
3. T3 (Double-Prefix Overwrite & Cleanup - C# Runtime):
   - Registers a virtual bot in HybridRoomRoster, calls HybridCardSelectBridge.TryPassThrough
     twice in succession (simulating Prefix #1 + Prefix #2 on CardSelectCmd.FromHand),
     asserts pending precomputed queue length == 1 (not 2), consumed result matches Prefix #2,
     and _lastTokenByBot has zero residue after consumption.
4. T4 (Redline Guard):
   - Dual-side DLL SHA-256 sync + zero modifications to frozen DLL/JSON/.onnx files.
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


def extract_class_or_method(src: str, anchor: str, max_len: int = 12000) -> str:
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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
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
        Environment.Exit(Test5290Runner.RunTests());
    }
}

public static class Test5290Runner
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

    private static int CountPendingPrecomputedForBot(ulong botNetId)
    {
        FieldInfo f = typeof(LocalDuoHost).GetField("_p2PendingChoices", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (f == null) return -1;
        object listObj = f.GetValue(null);
        IList list = listObj as IList;
        if (list == null) return -1;
        int count = 0;
        for (int i = 0; i < list.Count; i++)
        {
            object item = list[i];
            if (item == null) continue;
            FieldInfo fNet = item.GetType().GetField("OwnerNetId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fNet != null && (ulong)fNet.GetValue(item) == botNetId) count++;
        }
        return count;
    }

    public static int RunTests()
    {
        try
        {
            InitOfflineSubsystems();

            // T2: RunLocation roomId exact match check
            RunLocation locRoom0 = new RunLocation(0, new MapCoord(6, 1), 0);
            RunLocation locRoom0Same = new RunLocation(0, new MapCoord(6, 1), 0);
            RunLocation locRoomNull = new RunLocation(0, new MapCoord(6, 1), null);
            Check(HybridVirtualPeerPump.IsRunLocationSettledForRoomAction(false, locRoom0, locRoom0Same),
                "T2.1 IsRunLocationSettledForRoomAction(false, (0,(6,1),0), (0,(6,1),0)) == true");
            Check(!HybridVirtualPeerPump.IsRunLocationSettledForRoomAction(false, locRoom0, locRoomNull),
                "T2.2 IsRunLocationSettledForRoomAction(false, (0,(6,1),0), (0,(6,1),null)) == false");

            // T3: Double-Prefix overwrite prevents duplicate queue entries & cleans up _lastTokenByBot
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5290-start");
            LocalDuoHost.ClearP2PendingChoices("t-5290-start");
            HybridRoomRoster.SetTestHostContextForUnitTests(true);

            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            ENetHost fakeTransport = Uninit<ENetHost>();
            SetField(fakeTransport, "_isConnected", true);
            NetHostGameService fakeHostSvc = Uninit<NetHostGameService>();
            SetField(fakeHostSvc, "_netHost", fakeTransport);
            HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHostSvc, false);

            Player botPlayer = Uninit<Player>();
            SetField(botPlayer, "<NetId>k__BackingField", bot1);

            Type bridgeType = typeof(FlowPatches).GetNestedType("HybridCardSelectBridge", BindingFlags.NonPublic | BindingFlags.Public);
            Check(bridgeType != null, "T3.0 Found FlowPatches.HybridCardSelectBridge via reflection");
            MethodInfo mTryPass = bridgeType.GetMethod("TryPassThrough", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo mTryGetTok = bridgeType.GetMethod("TryGetLastTokenForTests", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            Func<NetPlayerChoiceResult> fn1 = delegate() { return PlayerChoiceResult.FromIndex(0).ToNetData(); };
            Func<NetPlayerChoiceResult> fn2 = delegate() { return PlayerChoiceResult.FromIndex(2).ToNetData(); };

            bool ok1 = (bool)mTryPass.Invoke(null, new object[] { botPlayer, fn1, "CardSelectFromHandBotPatch", "prefix1" });
            bool ok2 = (bool)mTryPass.Invoke(null, new object[] { botPlayer, fn2, "FromHand", "prefix2" });
            int pendingCount = CountPendingPrecomputedForBot(bot1);
            Check(ok1 && ok2 && pendingCount == 1,
                "T3.1 Consecutive double-Prefix TryPassThrough leaves strictly 1 pending choice (got " + pendingCount + ")");

            NetPlayerChoiceResult takenRes;
            int takenTok;
            string takenSrc;
            bool took = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(bot1, out takenRes, out takenTok, out takenSrc);
            Check(took && takenSrc == "FromHand" && takenRes.indexes != null && takenRes.indexes.Count == 1 && takenRes.indexes[0] == 2,
                "T3.2 Consumed decision matches Prefix #2 (src=FromHand, idx=2)");

            object[] tokArgs = new object[] { bot1, 0 };
            bool hasResidualTok = (bool)mTryGetTok.Invoke(null, tokArgs);
            Check(!hasResidualTok,
                "T3.3 _lastTokenByBot has zero residual entry after consumption");

            LocalDuoHost.ClearP2PendingChoices("t-5290-done");
            HybridRoomRoster.Clear("t-5290-done");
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
    print("=== Static Contracts & Full Harmony Target Scan (test_5_290) ===")

    # T4: Dual-side DLL SHA-256 & git frozen asset guard
    check(REPO_DLL.exists() and GAME_DLL.exists(), "T4.1 Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"T4.2 Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    git_res = subprocess.run(["git", "-C", str(REPO), "status", "--short"], capture_output=True, text=True)
    frozen_names = ("CombatSolver.dll", "SpireStrategist.dll", "STS2-RitsuLib.dll", "card_scores.json", ".onnx")
    touched_frozen = [
        ln for ln in git_res.stdout.splitlines()
        if any(f in ln for f in frozen_names) and not ln.strip().startswith("??")
    ]
    check(len(touched_frozen) == 0, f"T4.3 Zero modifications to frozen assets (found={touched_frozen})")

    cs_mod = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    cs_flow = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    cs_bridge = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")

    # T1: Full-repo Harmony target scan for CardSelectCmd / RelicSelectCmd Prefixes
    # Expected Prefix targets wired in AiTeammateMod.cs:
    expected_prefixes = [
        ("RelicSelectFromScreenPatch", "Prefix"),
        ("CardSelectFromDeckForTransformationPatch", "Prefix"),
        ("CardSelectFromDeckGenericPatch", "Prefix"),
        ("CardSelectFromDeckForUpgradePatch", "Prefix"),
        ("CardSelectFromDeckForRemovalPatch", "Prefix"),
        ("CardSelectFromHandBotPatch", "Prefix"),
        ("CardSelectFromSimpleGridPatch", "Prefix"),
        ("CardSelectFromSimpleGridForRewardsPatch", "Prefix"),
        ("CardSelectFromChooseABundleScreenPatch", "Prefix"),
        ("CardSelectFromChooseACardScreenPatch", "Prefix"),
        ("CardSelectFromDeckForEnchantmentPatch", "PrefixPlayerFilter"),
        ("CardSelectFromDeckForEnchantmentPatch", "PrefixCards"),
        ("CardSelectFromDeckForEnchantmentPatch", "PrefixPlayer"),
        ("InCombatCardSelectPatch", "FromChooseACardScreenPrefix"),
        ("InCombatCardSelectPatch", "FromSimpleGridPrefix"),
        ("InCombatCardSelectPatch", "FromSimpleGridForRewardsPrefix"),
        ("InCombatHandSelectPatch", "FromHandPrefix"),
        ("InCombatHandSelectPatch", "FromHandForDiscardPrefix"),
        ("InCombatHandSelectPatch", "FromHandForUpgradePrefix"),
        ("InCombatHandSelectPatch", "FromCombatPile4Prefix"),
        ("InCombatHandSelectPatch", "FromCombatPile5Prefix"),
    ]

    # Verify AiTeammateMod.cs didn't introduce any unmapped CardSelectCmd / RelicSelectCmd Prefix
    patched_classes = set(re.findall(
        r"FlowPatches\.(\w+)\),\s*\"(\w+)\"",
        cs_mod
    ))
    unmapped = []
    for cls_name, meth_name in patched_classes:
        if (cls_name in ("CardSelectCmdProbePatch", "CardSelectHybridCleanupPatch")):
            continue
        if ("CardSelect" in cls_name or "RelicSelect" in cls_name or "InCombatCardSelect" in cls_name or "InCombatHandSelect" in cls_name):
            if (cls_name, meth_name) not in expected_prefixes and "Postfix" not in meth_name:
                unmapped.append((cls_name, meth_name))
    check(len(unmapped) == 0, f"T1.1 Zero unmapped CardSelectCmd/RelicSelectCmd Harmony Prefixes in AiTeammateMod.cs (unmapped={unmapped})")

    # Verify every expected Prefix class/method routes via HybridCardSelectBridge.TryPassThrough and allows non-bot pass-through
    missing_bridge = []
    missing_human_guard = []
    for cls_name, meth_name in expected_prefixes:
        cls_body = extract_class_or_method(cs_flow, f"class {cls_name}", 80000)
        if meth_name == "Prefix" or cls_name == "CardSelectFromDeckForEnchantmentPatch":
            target_body = cls_body
        else:
            target_body = extract_class_or_method(cls_body, f"bool {meth_name}(", 15000)
            if "InCombatGridDecide(" in target_body:
                target_body += "\n" + extract_class_or_method(cls_body, "bool InCombatGridDecide(", 15000)
        if "HybridCardSelectBridge.TryPassThrough(" not in target_body:
            missing_bridge.append(f"{cls_name}.{meth_name}")
        if ("IsAiBot(" not in target_body and "IsManagedBotNetId(" not in target_body and "HasHybridRealMultiplayerBotForPlayer(" not in target_body):
            missing_human_guard.append(f"{cls_name}.{meth_name}")

    check(len(missing_bridge) == 0, f"T1.2 All {len(expected_prefixes)} CardSelectCmd/RelicSelectCmd Prefixes wire HybridCardSelectBridge.TryPassThrough (missing={missing_bridge})")
    check(len(missing_human_guard) == 0, f"T1.3 All {len(expected_prefixes)} Prefixes guard non-bot human pass-through (missing={missing_human_guard})")

    r_idx = cs_mod.find('"FromChooseARelicScreen"')
    relic_hook_block = cs_mod[r_idx:r_idx + 600] if r_idx >= 0 else ""
    check("CardSelectHybridCleanupPatch" in relic_hook_block,
          "T1.4 RelicSelectCmd.FromChooseARelicScreen mounts CardSelectHybridCleanupPatch.Postfix")

    # T2 static: RunLocation roomId fix in HybridMultiplayerHostBridge.cs
    get_state_loc = extract_class_or_method(cs_bridge, "RunLocation GetSafeStateRunLocation()", 800)
    get_cur_loc = extract_class_or_method(cs_bridge, "RunLocation GetSafeCurrentRunLocation()", 1000)
    check("rs.RunLocation" in get_state_loc and "new RunLocation(" not in get_state_loc,
          "T2.0a GetSafeStateRunLocation uses rs.RunLocation without new RunLocation(..., null)")
    check("rs.RunLocation" in get_cur_loc and "new RunLocation(" not in get_cur_loc,
          "T2.0b GetSafeCurrentRunLocation fallback uses rs.RunLocation without new RunLocation(..., null)")
    check("Deferred location-settled msg={0} bufLoc={1} stateLoc={2} isChanging={3}" in cs_bridge,
          "T2.0c EnqueueLocationSettledBotMessage includes rate-limited deferred diagnostic log")

    # Compile & run Test5290Runner
    scratch_dir = REPO / "scratch" / "bin"
    scratch_dir.mkdir(parents=True, exist_ok=True)
    cs_file = scratch_dir / "Test5290Runner.cs"
    exe_file = scratch_dir / "Test5290Runner.exe"
    rc_file = scratch_dir / "Test5290Runner.runtimeconfig.json"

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
    check(comp.returncode == 0, "Offline Test5290Runner compiles cleanly under csc.exe (C# 5)")
    if comp.returncode != 0:
        print(comp.stdout)
        print(comp.stderr)
        return 1

    shutil.copy2(REPO_DLL, scratch_dir / "AiTeammate.dll")
    run_res = subprocess.run(
        [DOTNET, str(exe_file), str(REPO / "mod"), str(STS2_DIR)],
        capture_output=True, text=True, encoding="utf-8", errors="replace"
    )
    print(run_res.stdout)
    if run_res.stderr:
        print(run_res.stderr)
    check(run_res.returncode == 0, f"Test5290Runner runtime checks all passed (exit code {run_res.returncode})")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
