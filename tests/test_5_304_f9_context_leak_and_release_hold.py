#!/usr/bin/env python3
"""Directive #5.304 verification suite:
1. Case 1 (Task 1): F9 hotkey unbinding from EndTurnHandlerFallbackPatch & FloatingEndTurnOverlay
   - NCombatUi F9 InputPrefix hook & aiteammate_end_turn_f9 removed
   - ToggleHoldKill("hotkey-F9") remains sole owner of F9
   - Runtime InputPrefix(InputEventKey F9) returns true and never updates LastRequest
2. Case 2 (Task 2): ActionQueueOwnerPatch leak prevention + 4P divergence heal + P3/P4/Hybrid EndTurn unlock
   - Hybrid bot action NEVER touches LocalContext.NetId; loopback bot swap wrapped in try-finally
   - CheckControlDivergenceGuard / IsBotControlDiverged covers P2/P3/P4 managed bots
   - ExitActionExecutionScope / ShouldUnlockP1ActionsAfterBotEndTurn unlocks P1 after P3/P4 & hybrid bot EndPlayerTurnAction
3. Case 3 (Task 3): ReleaseHold only targets managed AI bots, never last-slot remote humans
   - Runtime SelectReleaseHoldTargetBots on 4P CombatState (Host=1, Bot2, Bot3, RemoteHuman=8888 at index 3) returns strictly Bot2 & Bot3
4. Case 4 (Task 4): Observer PotionRebuildPrefix symmetry + 4P reward-gate map follow replay
   - PotionRebuildPrefix in ObserverOnly mode never increments P1InputLockDepth
   - ReplayMapVoteAfterRewardGate loops LocalSquadManager5_209.GetManagedBotPlayers
5. Red lines:
   - Strict C# 5 syntax in all 5 touched .cs files
   - Zero frozen assets in git status
   - All 3 AiTeammate.dll copies SHA-256 identical
"""

from __future__ import annotations

import hashlib
import json
import re
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

TOUCHED_CS = [
    REPO / "src" / "AiTeammateMod.cs",
    REPO / "src" / "AiTeammateUiOverlays.cs",
    REPO / "src" / "TurnCoordinator.cs",
    REPO / "src" / "LocalSquadManager5_209.cs",
    REPO / "src" / "FlowAndRoomPatches.cs",
]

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


def slice_between(src: str, start_marker: str, end_marker: str, fallback_len: int = 10000) -> str:
    start = src.find(start_marker)
    if start < 0:
        return ""
    end = src.find(end_marker, start + len(start_marker))
    return src[start:end] if end > start else src[start:start + fallback_len]


def strip_comments_and_strings(src: str) -> str:
    src = re.sub(r"//.*", "", src)
    src = re.sub(r"/\*.*?\*/", "", src, flags=re.S)
    src = re.sub(r'@"(?:""|[^"])*"', '""', src)
    src = re.sub(r'"(?:\\.|[^"\\])*"', '""', src)
    return src


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;

public static class Test5304Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static T Uninit<T>() where T : class
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            FieldInfo bf = t.GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (bf != null) { bf.SetValue(obj, val); return; }
            t = t.BaseType;
        }
        throw new MissingMemberException(obj.GetType().FullName, name);
    }

    static void InitOfflineSubsystems()
    {
        Type mm = typeof(ActionTypes).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManager");
        Type mms = typeof(ActionTypes).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManagerState");
        FieldInfo fState = mm != null ? mm.GetField("<State>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fState != null && mms != null) fState.SetValue(null, Enum.Parse(mms, "Initialized"));

        Type rh = typeof(ActionTypes).Assembly.GetType("MegaCrit.Sts2.Core.Helpers.ReflectionHelper");
        FieldInfo fModTypes = rh != null ? rh.GetField("_modTypes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fModTypes != null && fModTypes.GetValue(null) == null) fModTypes.SetValue(null, new Type[0]);

        Type ai = typeof(ActionTypes).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo");
        if (ai != null)
        {
            MethodInfo mAiInit = ai.GetMethod("Init", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (mAiInit != null) mAiInit.Invoke(null, null);
        }
        MessageTypes.Initialize();
        ActionTypes.Initialize();
        ModelDb.Init();
    }

    public class FakeInputEventKey
    {
        public bool Pressed { get { return true; } }
        public string Keycode { get { return "F9"; } }
        public string PhysicalKeycode { get { return "F9"; } }
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { modDir, scratchBin, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        InitOfflineSubsystems();

        // ---------------- Case 1: F9 InputPrefix no longer hijacks F9 end turn ----------------
        FieldInfo fLastReq = typeof(EndTurnHandlerFallbackPatch).GetField("LastRequest", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        DateTime prevReq = fLastReq != null ? (DateTime)fLastReq.GetValue(null) : DateTime.MinValue;
        bool prevObs = ObserverMode.ObserverOnlyModeRaw;
        try
        {
            ObserverMode.ObserverOnlyModeRaw = false;
            ObserverMode.InvalidateCache();
            bool inputCont = EndTurnHandlerFallbackPatch.InputPrefix(null, new object[] { new FakeInputEventKey() });
            DateTime curReq = fLastReq != null ? (DateTime)fLastReq.GetValue(null) : DateTime.MinValue;
            Check(inputCont && curReq == prevReq,
                "Case 1: EndTurnHandlerFallbackPatch.InputPrefix passes F9 through without submitting EndTurn");
        }
        finally
        {
            ObserverMode.ObserverOnlyModeRaw = prevObs;
            ObserverMode.InvalidateCache();
        }

        // ---------------- Case 2: Hybrid ActionQueueOwnerPatch keeps LocalContext intact & 4P divergence/unlock ----------------
        ulong? prevLocalNet = LocalContext.NetId;
        HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5304-start");
        try
        {
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            ulong bot2 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            ulong bot3 = HybridRoomRoster.GetVirtualBotNetIdForSlot(2);
            ENetHost fakeTransport = Uninit<ENetHost>();
            SetFieldOrProp(fakeTransport, "_isConnected", true);
            NetHostGameService fakeHostSvc = Uninit<NetHostGameService>();
            SetFieldOrProp(fakeHostSvc, "_netHost", fakeTransport);
            HybridRoomRoster.RegisterVirtualBot(bot2, 1, null, fakeHostSvc, false);
            HybridRoomRoster.RegisterVirtualBot(bot3, 2, null, fakeHostSvc, false);

            // 2a: Hybrid bot action (mismatch or normal) must NEVER switch LocalContext.NetId to Bot
            LocalContext.NetId = 1UL;
            ObserverMode.ObserverOnlyModeRaw = false;
            ObserverMode.InvalidateCache();
            Player bot2Player = Uninit<Player>();
            SetFieldOrProp(bot2Player, "<NetId>k__BackingField", bot2);
            UsePotionAction hybridPotionAct = new UsePotionAction(bot2Player, 0u, null, null, false);

            bool retHybrid = ActionQueueOwnerPatch.Prefix(null, hybridPotionAct);
            Check(!retHybrid && LocalContext.NetId.HasValue && LocalContext.NetId.Value == 1UL,
                "Case 2a: ActionQueueOwnerPatch.Prefix routes hybrid bot UsePotionAction without altering LocalContext.NetId (stays 1)");

            // 2b: CheckControlDivergenceGuard predicate covers P2/P3/P4 in local duo & disables in observer/hybrid
            Check(!TurnCoordinator.IsBotControlDiverged(false, true, bot2, 1UL),
                "Case 2b: IsBotControlDiverged returns false in hybrid room");
            Check(!TurnCoordinator.IsBotControlDiverged(true, false, bot2, 1UL),
                "Case 2b: IsBotControlDiverged returns false in observer mode");
            Check(TurnCoordinator.IsBotControlDiverged(false, false, bot2, 1UL),
                "Case 2b: IsBotControlDiverged detects P2 bot NetId leak");
            Check(TurnCoordinator.IsBotControlDiverged(false, false, bot3, 1UL),
                "Case 2b: IsBotControlDiverged detects P3/P4 bot NetId leak");
            Check(!TurnCoordinator.IsBotControlDiverged(false, false, 1UL, 1UL),
                "Case 2b: IsBotControlDiverged ignores Host P1 NetId");

            // 2c: ShouldUnlockP1ActionsAfterBotEndTurn handles 3P/4P & hybrid completed EndPlayerTurnAction
            Check(AttributionPatches.ShouldUnlockP1ActionsAfterBotEndTurn("after-action-finished", true, true, false, 0, false),
                "Case 2c: ShouldUnlockP1ActionsAfterBotEndTurn allows unlock on after-action-finished");
            Check(AttributionPatches.ShouldUnlockP1ActionsAfterBotEndTurn("execute-task-continue", true, true, false, 0, false),
                "Case 2c: ShouldUnlockP1ActionsAfterBotEndTurn allows unlock on execute-task-continue");
            Check(!AttributionPatches.ShouldUnlockP1ActionsAfterBotEndTurn("after-action-finished", true, false, false, 0, false),
                "Case 2c: ShouldUnlockP1ActionsAfterBotEndTurn skips non-bot owners");
            Check(!AttributionPatches.ShouldUnlockP1ActionsAfterBotEndTurn("after-action-finished", true, true, false, 1, false),
                "Case 2c: ShouldUnlockP1ActionsAfterBotEndTurn defers while P2ActionSenderScopeDepth > 0");
            Check(!AttributionPatches.ShouldUnlockP1ActionsAfterBotEndTurn("after-action-finished", true, true, false, 0, true),
                "Case 2c: ShouldUnlockP1ActionsAfterBotEndTurn skips if P1 already ready to end turn");

            // ---------------- Case 3: ReleaseHold targets ONLY managed AI bots, never last-slot remote human ----------------
            CombatState fakeCs = Uninit<CombatState>();
            List<Creature> allies4p = new List<Creature>();

            Player hostHuman = Uninit<Player>();
            SetFieldOrProp(hostHuman, "<NetId>k__BackingField", 1UL);
            Creature c1 = Uninit<Creature>();
            SetFieldOrProp(c1, "_currentHp", 50);
            SetFieldOrProp(c1, "<Player>k__BackingField", hostHuman);

            Creature c2 = Uninit<Creature>();
            SetFieldOrProp(c2, "_currentHp", 50);
            SetFieldOrProp(c2, "<Player>k__BackingField", bot2Player);
            SetFieldOrProp(bot2Player, "<Creature>k__BackingField", c2);

            Player bot3Player = Uninit<Player>();
            SetFieldOrProp(bot3Player, "<NetId>k__BackingField", bot3);
            Creature c3 = Uninit<Creature>();
            SetFieldOrProp(c3, "_currentHp", 50);
            SetFieldOrProp(c3, "<Player>k__BackingField", bot3Player);
            SetFieldOrProp(bot3Player, "<Creature>k__BackingField", c3);

            // Remote human in LAST slot (index 3)! Must NEVER be picked by ReleaseHold!
            Player remoteHumanLast = Uninit<Player>();
            SetFieldOrProp(remoteHumanLast, "<NetId>k__BackingField", 76561198000008888UL);
            Creature c4 = Uninit<Creature>();
            SetFieldOrProp(c4, "_currentHp", 50);
            SetFieldOrProp(c4, "<Player>k__BackingField", remoteHumanLast);
            SetFieldOrProp(remoteHumanLast, "<Creature>k__BackingField", c4);

            allies4p.Add(c1);
            allies4p.Add(c2);
            allies4p.Add(c3);
            allies4p.Add(c4);
            SetFieldOrProp(fakeCs, "_allies", allies4p);
            SetFieldOrProp(fakeCs, "_enemies", new List<Creature>());

            List<Player> holdTargets = TurnCoordinator.SelectReleaseHoldTargetBots(fakeCs, delegate(Player b) { return false; });
            Check(holdTargets.Count == 2 && holdTargets[0].NetId == bot2 && holdTargets[1].NetId == bot3,
                "Case 3: SelectReleaseHoldTargetBots selects strictly [bot2, bot3] and ignores last-slot remote human (count=" + holdTargets.Count + ")");
        }
        finally
        {
            LocalContext.NetId = prevLocalNet;
            ObserverMode.ObserverOnlyModeRaw = prevObs;
            ObserverMode.InvalidateCache();
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5304-end");
            HybridRoomRoster.SetTestHostContextForUnitTests(false);
        }

        // ---------------- Case 4: Observer PotionRebuildPrefix leaves P1InputLockDepth symmetrical ----------------
        int depthBefore = TurnCoordinator.P1InputLockDepth;
        try
        {
            ObserverMode.ObserverOnlyModeRaw = true;
            ObserverMode.InvalidateCache();
            DateTime st;
            TimingPatches.PotionRebuildPrefix(out st);
            Check(TurnCoordinator.P1InputLockDepth == depthBefore,
                "Case 4: Observer PotionRebuildPrefix does NOT increment P1InputLockDepth (before=" + depthBefore + ", after=" + TurnCoordinator.P1InputLockDepth + ")");
            TimingPatches.PotionRebuildPostfix(st);
            Check(TurnCoordinator.P1InputLockDepth == depthBefore,
                "Case 4: Observer PotionRebuildPostfix preserves exact P1InputLockDepth");

            ObserverMode.ObserverOnlyModeRaw = false;
            ObserverMode.InvalidateCache();
            if (!ObserverMode.IsObserverOnlyActive())
            {
                DateTime st2;
                TimingPatches.PotionRebuildPrefix(out st2);
                Check(TurnCoordinator.P1InputLockDepth == depthBefore + 1,
                    "Case 4: Active-AI PotionRebuildPrefix increments P1InputLockDepth symmetrically");
                TimingPatches.PotionRebuildPostfix(st2);
                Check(TurnCoordinator.P1InputLockDepth == depthBefore,
                    "Case 4: Active-AI PotionRebuildPostfix decrements P1InputLockDepth back to baseline");
            }
        }
        finally
        {
            TurnCoordinator.P1InputLockDepth = depthBefore;
            ObserverMode.ObserverOnlyModeRaw = prevObs;
            ObserverMode.InvalidateCache();
        }

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    sources = {}
    for p in TOUCHED_CS:
        check(p.exists(), f"Source exists: {p.name}")
        sources[p.name] = p.read_text(encoding="utf-8")

    mod_src = sources["AiTeammateMod.cs"]
    ui_src = sources["AiTeammateUiOverlays.cs"]
    tc_src = sources["TurnCoordinator.cs"]
    flow_src = sources["FlowAndRoomPatches.cs"]

    # ---------- Case 1 static contracts ----------
    check('EndTurnHandlerFallbackPatch), "InputPrefix"' not in mod_src
          and 'Submit("hotkey-F9")' not in mod_src
          and 'end-turn hotkey F9 enabled' not in mod_src,
          "Case 1: AiTeammateMod removes NCombatUi F9 InputPrefix hook and Submit(\"hotkey-F9\")")
    check("aiteammate_end_turn_f9" not in ui_src and 'Submit("hotkey-F9")' not in ui_src,
          "Case 1: FloatingEndTurnOverlay removes aiteammate_end_turn_f9 and hotkey-F9 Submit")
    check("if (!FlowCoordinator.FloatingEndTurnEnabled)" in ui_src
          and 'Submit("floating-endturn-click")' in ui_src,
          "Case 1: FloatingEndTurnOverlay preserves click Submit and fast-exit guard")
    check('HotkeyHoldKillAction = "aiteammate_toggle_hold_kill_f9"' in ui_src
          and 'ToggleHoldKill("hotkey-F9")' in ui_src,
          "Case 1: F9 remains exclusively bound to ToggleHoldKill")

    # ---------- Case 2 static contracts ----------
    aqop = slice_between(mod_src, "public static class ActionQueueOwnerPatch", "public static class AttributionPatches", 15000)
    hy_pos = aqop.find("HybridRoomRoster.HasHybridRealMultiplayerBots() && HybridRoomRoster.IsHybridRealMultiplayerBot(resolvedBotId)")
    swap_pos = aqop.find("LocalContext.NetId = resolvedBotId;")
    try_pos = aqop.find("try", aqop.find("bool hadPrevLocal"))
    fin_pos = aqop.find("finally", try_pos) if try_pos >= 0 else -1
    check(0 < hy_pos < swap_pos and 0 < try_pos < swap_pos < fin_pos,
          "Case 2: ActionQueueOwnerPatch handles hybrid before LocalContext write and wraps loopback swap in try-finally")

    exit_src = slice_between(mod_src, "public static bool ShouldUnlockP1ActionsAfterBotEndTurn(", "public static class ActionExecutionWindowPatch", 8000)
    check("ShouldUnlockP1ActionsAfterBotEndTurn" in exit_src
          and "TryUnlockP1ActionsAfterBotEndTurn" in exit_src
          and "else if (!ObserverMode.IsObserverOnlyActive()" in exit_src
          and "LocalSquadManager5_209.IsAiBotNetId(action.OwnerId)" in exit_src,
          "Case 2: ExitActionExecutionScope unlocks P1 for 3P/4P & hybrid EndPlayerTurnAction outside p2Scope")

    div_src = slice_between(tc_src, "public static bool IsBotControlDiverged(", "public static int GetPlayerHandCardCount(", 5000)
    check("LocalSquadManager5_209.IsAiBotNetId(localNetId)" in div_src
          and "combatState.Players[combatState.Players.Count - 1]" not in div_src,
          "Case 2: CheckControlDivergenceGuard generalized to all managed AI bots (P2/P3/P4)")

    # ---------- Case 3 static contracts ----------
    rel_src = slice_between(tc_src, "public static List<Player> SelectReleaseHoldTargetBots(", "public static void LogTurnSummary(", 5000)
    check("combatState.Players[combatState.Players.Count - 1]" not in rel_src
          and "PlayerCmd.EndTurn(" not in rel_src
          and "LocalSquadManager5_209.GetManagedBotPlayers(combatState)" in rel_src
          and 'EnqueueP2EndTurnInternal(bot, "DirectEndTurnHybridRedirect")' in rel_src
          and "EnqueueP2EndTurn(bot)" in rel_src,
          "Case 3: ReleaseHold targets only managed AI bots via EnqueueP2EndTurn / HybridVirtualPeerPump")

    # ---------- Case 4 static contracts ----------
    pr_src = slice_between(flow_src, "public static void PotionRebuildPrefix(", "public static void RelicRebuildPrefix(", 2500)
    p_obs = pr_src.find("if (ObserverMode.IsObserverOnlyActive())")
    p_inc = pr_src.find("TurnCoordinator.P1InputLockDepth++")
    check(0 < p_obs < p_inc,
          "Case 4: PotionRebuildPrefix guards ObserverMode.IsObserverOnlyActive() before incrementing P1InputLockDepth")

    rep_src = slice_between(flow_src, "private static async void ReplayMapVoteAfterRewardGate(", "private static async void ReplayMapVoteAfterShopGate(", 4500)
    if not rep_src:
        rep_src = slice_between(flow_src, "private static async void ReplayMapVoteAfterRewardGate(", "public static bool BeforeMapVote(", 4500)
    check("LocalSquadManager5_209.GetManagedBotPlayers(GetRunState())" in rep_src
          and "!HybridRoomRoster.HasHybridRealMultiplayerBots()" in rep_src,
          "Case 4: ReplayMapVoteAfterRewardGate loops all living managed bots (P2/P3/P4)")

    # ---------- Red lines ----------
    for name, raw in sources.items():
        cleaned = strip_comments_and_strings(raw)
        c5_ok = all(tok not in cleaned for tok in ("?.", "?[", "nameof(", "out var ", "??=")) and ('$' + '"') not in raw
        check(c5_ok, f"Red line: strict C# 5 syntax clean in {name}")

    gs = subprocess.run(["git", "-C", str(REPO), "status", "-s"], capture_output=True, text=True, check=True)
    for frozen in ("card_scores.json", "CombatSolver.dll", "SpireStrategist.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(frozen not in gs.stdout, f"Red line: frozen asset '{frozen}' untouched in git status")

    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(),
          "Red line: all 3 AiTeammate.dll outputs exist")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        check(h_repo == h_game == h_scratch,
              f"Red line: all 3 AiTeammate.dll SHA-256 identical ({h_repo[:12]}...)")

    # ---------- Compiled C# runtime tests ----------
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5304Runner.cs"
    exe_path = bin_dir / "Test5304Runner.exe"
    rc_path = bin_dir / "Test5304Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
        "System.IO.dll", "System.IO.FileSystem.dll",
        "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    cmd = [CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
           "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
           f"/out:{exe_path}", f"/r:{REPO_DLL}"]
    for r in refs:
        rp = STS2_DIR / r
        if rp.exists():
            cmd.append(f"/r:{rp}")
    cmd.append(str(cs_path))

    comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if comp.stdout:
        print(comp.stdout)
    if comp.stderr:
        print(comp.stderr)
    check(comp.returncode == 0, f"C# Test5304Runner compiled cleanly (rc={comp.returncode})")

    if comp.returncode == 0:
        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
            }
        }), encoding="utf-8")
        proc = subprocess.run([DOTNET, "exec", str(exe_path)], capture_output=True, text=True, encoding="utf-8", errors="replace")
        if proc.stdout:
            print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        check(proc.returncode == 0, f"C# Test5304Runner passed all runtime assertions (rc={proc.returncode})")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_304_f9_context_leak_and_release_hold] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
