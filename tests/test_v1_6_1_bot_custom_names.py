#!/usr/bin/env python3
"""Directive v1.6.1-PR2-BotCustomNames offline verification suite:
1. Sanitization & truncation (Chinese/English/whitespace, control chars, >24 chars, whitespace-only fallback).
2. Slot resolution & zero intrusion (Hybrid 1..3, real human SteamID / Host / 0UL ignored, LocalDuo active/inactive isolation).
3. JSON round-trip with Chinese / quotes / backslashes + legacy JSON backward compatibility.
4. Static contract checks: exact Harmony hook targets (SteamPlatformUtilStrategy & NullPlatformUtilStrategy,
   NOT PlatformUtil.GetPlayerName), strict C# 5, zero empty catch in BotCustomNameStore.cs, 3-way DLL SHA-256 match.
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
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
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
    no_comments = re.sub(r"/\*.*?\*/", "", no_comments, flags=re.S)
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


CS_RUNNER = r"""
using System;
using System.IO;
using System.Reflection;
using AiTeammate;

class Program
{
    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string name = new AssemblyName(e.Name).Name + ".dll";
            string cand = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            string candMod = Path.Combine(@"F:\dev\AiTeammate\mod", name);
            if (File.Exists(candMod)) return Assembly.LoadFrom(candMod);
            return null;
        };

        Type runnerType = typeof(Program).Assembly.GetType("TestV161BotCustomNamesRunner");
        MethodInfo m = runnerType.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public static class TestV161BotCustomNamesRunner
{
    private static int _p = 0;
    private static int _f = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _p++; Console.WriteLine("[PASS] " + msg); }
        else { _f++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static void SetLocalDuoTestFlag(bool active)
    {
        MethodInfo m = typeof(BotCustomNameStore).GetMethod(
            "SetTestLocalDuoActiveForUnitTests",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        m.Invoke(null, new object[] { active });
    }

    public static int RunTests()
    {
        try
        {
            BotCustomNameStore.ResetAllForTests();

            // 1. Sanitization & truncation
            Check(BotCustomNameStore.SanitizeName(null) == "",
                "T1.1 SanitizeName(null) returns empty");
            Check(BotCustomNameStore.SanitizeName("   \t\r\n  ") == "",
                "T1.2 SanitizeName(whitespace/control) returns empty");
            Check(BotCustomNameStore.SanitizeName("  铁甲战士\r\n\t\u0001Alpha  ") == "铁甲战士Alpha",
                "T1.3 SanitizeName trims whitespace and strips CR/LF/TAB/control chars while preserving CJK + ASCII");
            string longRaw = "123456789012345678901234567890";
            string truncated = BotCustomNameStore.SanitizeName(longRaw);
            Check(truncated.Length == 24 && truncated == "123456789012345678901234",
                "T1.4 SanitizeName truncates names longer than 24 chars");
            string longCjk = "一二三四五六七八九十一二三四五六七八九十一二三四五六七八";
            string truncCjk = BotCustomNameStore.SanitizeName(longCjk);
            Check(truncCjk.Length == 24,
                "T1.5 SanitizeName truncates CJK names cleanly to 24 chars");

            // 2. Hybrid slot resolution & zero intrusion
            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            ulong bot2 = HybridRoomRoster.GetVirtualBotNetIdForSlot(2);
            ulong bot3 = HybridRoomRoster.GetVirtualBotNetIdForSlot(3);
            ulong realHuman = 76561198012345678UL;
            ulong hostId = 76561198000000001UL;

            int slot;
            string disp;
            Check(BotCustomNameStore.TryResolveBotSlot(bot1, out slot) && slot == 1,
                "T2.1 Hybrid bot1 resolves to slot 1");
            Check(BotCustomNameStore.TryResolveBotSlot(bot2, out slot) && slot == 2,
                "T2.2 Hybrid bot2 resolves to slot 2");
            Check(BotCustomNameStore.TryResolveBotSlot(bot3, out slot) && slot == 3,
                "T2.3 Hybrid bot3 resolves to slot 3");
            Check(!BotCustomNameStore.TryResolveBotSlot(0UL, out slot)
                && !BotCustomNameStore.TryResolveBotSlot(1UL, out slot)
                && !BotCustomNameStore.TryResolveBotSlot(realHuman, out slot)
                && !BotCustomNameStore.TryResolveBotSlot(hostId, out slot),
                "T2.4 Non-bot IDs (0UL, 1UL, real human SteamID, Host ID) return false (zero intrusion)");

            // Default fallback when custom name is empty/whitespace
            BotCustomNameStore.SetCustomName(1, "   ");
            Check(BotCustomNameStore.TryResolveDisplayName(bot1, out disp) && disp == "AI #1",
                "T2.5 Empty/whitespace custom name falls back to friendly default 'AI #1'");
            BotCustomNameStore.SetCustomName(2, "小静默");
            Check(BotCustomNameStore.TryResolveDisplayName(bot2, out disp) && disp == "小静默",
                "T2.6 Custom name overrides default display name for slot 2");
            Check(!BotCustomNameStore.TryResolveDisplayName(realHuman, out disp),
                "T2.7 TryResolveDisplayName returns false for real human SteamID");

            // LocalDuo active vs inactive isolation
            SetLocalDuoTestFlag(false);
            Check(!BotCustomNameStore.TryResolveBotSlot(2UL, out slot)
                && !BotCustomNameStore.TryResolveBotSlot(3UL, out slot)
                && !BotCustomNameStore.TryResolveBotSlot(4UL, out slot)
                && !BotCustomNameStore.TryResolveBotSlot(1000UL, out slot),
                "T2.8 LocalDuo IDs (2..4, 1000..3000) are NOT matched when LocalDuo is inactive");

            SetLocalDuoTestFlag(true);
            Check(BotCustomNameStore.TryResolveBotSlot(2UL, out slot) && slot == 1
                && BotCustomNameStore.TryResolveBotSlot(3UL, out slot) && slot == 2
                && BotCustomNameStore.TryResolveBotSlot(4UL, out slot) && slot == 3
                && BotCustomNameStore.TryResolveBotSlot(1000UL, out slot) && slot == 1
                && BotCustomNameStore.TryResolveBotSlot(2000UL, out slot) && slot == 2
                && BotCustomNameStore.TryResolveBotSlot(3000UL, out slot) && slot == 3
                && !BotCustomNameStore.TryResolveBotSlot(1UL, out slot),
                "T2.9 LocalDuo IDs (2..4 and 1000/2000/3000) map to slots 1..3 when active; P1 (1UL) untouched");
            Check(BotCustomNameStore.TryResolveDisplayName(3UL, out disp) && disp == "小静默",
                "T2.10 LocalDuo slot 2 shares BotCustomNameStore with Hybrid slot 2");
            Check(BotCustomNameStore.TryResolveDisplayName(2UL, out disp) && disp == "AI #1",
                "T2.11 LocalDuo slot 1 uncustomized falls back to 'AI #1'");
            SetLocalDuoTestFlag(false);

            // Postfix direct invocation check
            string origResult = "76561202255232770";
            BotCustomNamePatches.GetPlayerNamePostfix(bot2, ref origResult);
            Check(origResult == "小静默",
                "T2.12 GetPlayerNamePostfix rewrites virtual bot name to custom name");
            string humanResult = "RealHumanPlayer";
            BotCustomNamePatches.GetPlayerNamePostfix(realHuman, ref humanResult);
            Check(humanResult == "RealHumanPlayer",
                "T2.13 GetPlayerNamePostfix leaves real human player name untouched");

            // 3. JSON round-trip & legacy backward compatibility
            BotCustomNameStore.SetAllCustomNames(new string[]
            {
                "铁甲\"老大\"\\1",
                "Silent_AI",
                "  故障机器人  "
            });
            string serializedArr = BotCustomNameStore.SerializeCustomNamesJsonArray();
            string fakeSettingsJson = "{\n  \"coordinationEnabled\": false,\n  \"botCustomNames\": " + serializedArr + "\n}";
            string[] parsed = BotCustomNameStore.ParseCustomNamesFromSettingsJson(fakeSettingsJson);
            Check(parsed.Length == 3
                && parsed[0] == "铁甲\"老大\"\\1"
                && parsed[1] == "Silent_AI"
                && parsed[2] == "故障机器人",
                "T3.1 JSON round-trip preserves Chinese, quotes, and backslashes accurately");

            string legacyJson = "{\n  \"coordinationEnabled\": false,\n  \"autoShopEnabled\": true\n}";
            string[] legacyParsed = BotCustomNameStore.ParseCustomNamesFromSettingsJson(legacyJson);
            Check(legacyParsed.Length == 3 && legacyParsed[0] == "" && legacyParsed[1] == "" && legacyParsed[2] == "",
                "T3.2 Legacy settings JSON without botCustomNames cleanly defaults to [\"\", \"\", \"\"]");

            string defaultJson = ModEntry.GetDefaultSettingsJson();
            Check(defaultJson.IndexOf("\"botCustomNames\"", StringComparison.Ordinal) >= 0,
                "T3.3 ModEntry.GetDefaultSettingsJson includes botCustomNames field");

            // 4. Directive v1.6.1-PR3-LocalDuoStateReset runtime tests
            // Use FormatterServices.GetUninitializedObject so offline tests never invoke Godot native OS/Logger cctors.
            BotCustomNameStore.ResetAllForTests();
            LocalDuoHost.DeactivateForRealMultiplayerOrMenu("t4-preclean");
            FieldInfo fActiveHost = typeof(LocalDuoHost).GetField("_activeHost", BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo fActiveService = typeof(LocalDuoHost).GetField("_activeService", BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo fNetHost = typeof(MegaCrit.Sts2.Core.Multiplayer.NetHostGameService).GetField("_netHost", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            FieldInfo fIsConn = typeof(LocalLoopbackTestNetHost).GetField("_isConnected", BindingFlags.Instance | BindingFlags.NonPublic);

            MegaCrit.Sts2.Core.Multiplayer.NetHostGameService loopSvc = MakeUninitializedHostService();
            LocalLoopbackTestNetHost loopHost = MakeUninitializedLoopbackHost(loopSvc, true);
            fNetHost.SetValue(loopSvc, loopHost);
            fActiveHost.SetValue(null, loopHost);
            fActiveService.SetValue(null, loopSvc);
            Check(LocalDuoHost.IsLocalDuoHostActive && loopHost.IsConnected,
                "T4.1 Simulated stale LocalDuoHost residue reports IsLocalDuoHostActive=true");
            Check(LocalDuoHost.IsLocalLoopbackNetService(loopSvc),
                "T4.2 LocalDuo loopback NetHostGameService is recognized as loopback");

            MegaCrit.Sts2.Core.Multiplayer.NetHostGameService realSvc = MakeUninitializedHostService();
            Check(!LocalDuoHost.IsLocalLoopbackNetService(realSvc),
                "T4.3 Real non-loopback NetHostGameService is NOT misclassified as LocalDuo loopback");

            LocalDuoHost.DeactivateForRealMultiplayerOrMenu("t4-real-mp-entry");
            Check(!LocalDuoHost.IsLocalDuoHostActive && !loopHost.IsConnected && fActiveHost.GetValue(null) == null && fActiveService.GetValue(null) == null,
                "T4.4 DeactivateForRealMultiplayerOrMenu clears _activeHost, _activeService, stops loopback host, and resets IsLocalDuoHostActive=false");

            bool secondCallOk = true;
            try { LocalDuoHost.DeactivateForRealMultiplayerOrMenu("t4-idempotent"); }
            catch { secondCallOk = false; }
            Check(secondCallOk && !LocalDuoHost.IsLocalDuoHostActive,
                "T4.5 DeactivateForRealMultiplayerOrMenu is idempotent on repeated calls");

            // Simulate residue cleared by MainMenuOrGameReadyPostfix
            FieldInfo fTicker = typeof(LocalDuoHost).GetField("_tickerAttached", BindingFlags.Static | BindingFlags.NonPublic);
            bool prevTicker = (bool)fTicker.GetValue(null);
            fTicker.SetValue(null, true);
            MegaCrit.Sts2.Core.Multiplayer.NetHostGameService loopSvc2 = MakeUninitializedHostService();
            LocalLoopbackTestNetHost loopHost2 = MakeUninitializedLoopbackHost(loopSvc2, true);
            fNetHost.SetValue(loopSvc2, loopHost2);
            fActiveHost.SetValue(null, loopHost2);
            fActiveService.SetValue(null, loopSvc2);
            LocalDuoHost.MainMenuOrGameReadyPostfix();
            fTicker.SetValue(null, prevTicker);
            Check(!LocalDuoHost.IsLocalDuoHostActive && !loopHost2.IsConnected && fActiveHost.GetValue(null) == null,
                "T4.6 MainMenuOrGameReadyPostfix clears lingering LocalDuoHost state when no run is in progress");

            // Simulate residue cleared by RunCleanUpPostfix
            MegaCrit.Sts2.Core.Multiplayer.NetHostGameService loopSvc3 = MakeUninitializedHostService();
            LocalLoopbackTestNetHost loopHost3 = MakeUninitializedLoopbackHost(loopSvc3, true);
            fNetHost.SetValue(loopSvc3, loopHost3);
            fActiveHost.SetValue(null, loopHost3);
            fActiveService.SetValue(null, loopSvc3);
            LocalDuoHost.RunCleanUpPostfix();
            Check(!LocalDuoHost.IsLocalDuoHostActive && !loopHost3.IsConnected && fActiveHost.GetValue(null) == null,
                "T4.7 RunCleanUpPostfix clears lingering LocalDuoHost state");

            LocalDuoHost.DeactivateForRealMultiplayerOrMenu("t4-postclean");
            BotCustomNameStore.ResetAllForTests();
            Console.WriteLine(string.Format("SUMMARY: pass={0} fail={1}", _p, _f));
            return _f == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL: " + ex);
            return 2;
        }
    }

    private static MegaCrit.Sts2.Core.Multiplayer.NetHostGameService MakeUninitializedHostService()
    {
        return (MegaCrit.Sts2.Core.Multiplayer.NetHostGameService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
            typeof(MegaCrit.Sts2.Core.Multiplayer.NetHostGameService));
    }

    private static LocalLoopbackTestNetHost MakeUninitializedLoopbackHost(MegaCrit.Sts2.Core.Multiplayer.NetHostGameService svc, bool connected)
    {
        LocalLoopbackTestNetHost host = (LocalLoopbackTestNetHost)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
            typeof(LocalLoopbackTestNetHost));
        BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        Type t = typeof(LocalLoopbackTestNetHost);
        t.GetField("_service", bf).SetValue(host, svc);
        t.GetField("_isConnected", bf).SetValue(host, connected);
        t.GetField("_hostNetId", bf).SetValue(host, 1UL);
        t.GetField("_peerIds", bf).SetValue(host, new System.Collections.Generic.List<ulong>());
        t.GetField("_botNetIds", bf).SetValue(host, new System.Collections.Generic.List<ulong> { 2UL });
        t.GetField("_queueLock", bf).SetValue(host, new object());
        t.GetField("_pendingCombatSyncRetries", bf).SetValue(host, Activator.CreateInstance(t.GetField("_pendingCombatSyncRetries", bf).FieldType));
        t.GetField("_repliedReadyEnemyTurnKeys", bf).SetValue(host, new System.Collections.Generic.HashSet<string>());
        t.GetField("_repliedActVoteKeys", bf).SetValue(host, new System.Collections.Generic.HashSet<string>());
        t.GetField("_filteredUnknownFirstBytes", bf).SetValue(host, new System.Collections.Generic.HashSet<byte>());
        // Initialize outbound queue field regardless of element type
        FieldInfo fOut = t.GetField("_outboundBotToHost", bf);
        if (fOut != null) fOut.SetValue(host, Activator.CreateInstance(fOut.FieldType));
        return host;
    }
}
"""


def main() -> int:
    print("=== Directive v1.6.1-PR2-BotCustomNames Verification ===")

    # 1. 3-way DLL SHA-256 verification
    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(),
          "All 3 AiTeammate.dll locations exist (repo/mod, game/mods, scratch/bin)")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        check(h_repo == h_game == h_scratch, f"3-way DLL SHA-256 match ({h_repo[:16]}...)")

    # 2. Static Harmony hook target check & strict C# 5 & zero empty catch
    store_cs = (REPO / "src" / "BotCustomNameStore.cs").read_text(encoding="utf-8")
    check("MegaCrit.Sts2.Core.Platform.Steam.SteamPlatformUtilStrategy" in store_cs
          and "MegaCrit.Sts2.Core.Platform.Null.NullPlatformUtilStrategy" in store_cs,
          "BotCustomNamePatches targets SteamPlatformUtilStrategy and NullPlatformUtilStrategy")
    store_cs_code = strip_comments_and_strings(store_cs)
    check("typeof(PlatformUtil)" not in store_cs_code and "PlatformUtil.GetPlayerName" not in store_cs_code,
          "BotCustomNamePatches does NOT hook JIT-inlined PlatformUtil.GetPlayerName")
    check(re.search(r"\bcatch\s*\{\s*\}", store_cs) is None,
          "BotCustomNameStore.cs has zero empty catch blocks")

    for p in [
        REPO / "src" / "BotCustomNameStore.cs",
        REPO / "src" / "HybridMultiplayerHostBridge.cs",
        REPO / "src" / "LocalDuoHost.cs",
        REPO / "src" / "AiTeammateUiOverlays.cs",
    ]:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        check("?." not in txt and "?[" not in txt and "??=" not in txt
              and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 2b. PR3 LocalDuoStateReset static contract checks
    local_cs = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    hybrid_cs = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")
    check("public static void DeactivateForRealMultiplayerOrMenu(string reason)" in local_cs,
          "LocalDuoHost.cs defines public DeactivateForRealMultiplayerOrMenu(string reason)")
    idx_cs_start = hybrid_cs.find("public static void OnCharacterSelectInitMultiplayerAsHostPostfix(")
    idx_cs_end = hybrid_cs.find("private static void RefreshHybridLobbyUiDeferred()")
    cs_body = hybrid_cs[idx_cs_start:idx_cs_end] if idx_cs_start >= 0 and idx_cs_end > idx_cs_start else ""
    check(
        "NetHostGameService hostSvc = gameService as NetHostGameService;" in cs_body
        and "LocalDuoHost.IsLocalLoopbackNetService(hostSvc)" in cs_body
        and 'LocalDuoHost.DeactivateForRealMultiplayerOrMenu("OnCharacterSelectInitMultiplayerAsHostPostfix")' in cs_body
        and cs_body.find("IsLocalLoopbackNetService(hostSvc)") < cs_body.find("DeactivateForRealMultiplayerOrMenu("),
        "OnCharacterSelectInitMultiplayerAsHostPostfix checks NetHostGameService + !IsLocalLoopbackNetService before self-healing")
    idx_ld_start = hybrid_cs.find("public static void TryReconnectVirtualBotsInLoadLobby(")
    idx_ld_end = hybrid_cs.find("public sealed class", idx_ld_start) if idx_ld_start >= 0 else -1
    ld_body = hybrid_cs[idx_ld_start:idx_ld_end] if idx_ld_start >= 0 and idx_ld_end > idx_ld_start else hybrid_cs[idx_ld_start:]
    check(
        "LocalDuoHost.IsLocalLoopbackNetService(hostSvc)" in ld_body
        and 'LocalDuoHost.DeactivateForRealMultiplayerOrMenu("TryReconnectVirtualBotsInLoadLobby")' in ld_body
        and ld_body.find("IsLocalLoopbackNetService(hostSvc)") < ld_body.find("DeactivateForRealMultiplayerOrMenu("),
        "TryReconnectVirtualBotsInLoadLobby checks NetHostGameService + !IsLocalLoopbackNetService before self-healing")
    check('LocalDuoHost.DeactivateForRealMultiplayerOrMenu("StartRunLobby.CleanUp(disconnectSession=true)")' in hybrid_cs
          and 'LocalDuoHost.DeactivateForRealMultiplayerOrMenu("LoadRunLobby.CleanUp(disconnectSession=true)")' in hybrid_cs,
          "StartRunLobby and LoadRunLobby cleanup hooks deactivate LocalDuoHost on disconnect")

    # 3. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "TestV161BotCustomNamesRunner.cs"
    exe_dll = bin_dir / "TestV161BotCustomNamesRunner.exe"
    rc_path = bin_dir / "TestV161BotCustomNamesRunner.runtimeconfig.json"
    cs_path.write_text(CS_RUNNER, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Console.dll", "System.Linq.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    args = [CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_dll}", f"/r:{REPO_DLL}"]
    for r in refs:
        rp = STS2_DIR / r
        if rp.exists():
            args.append(f"/r:{rp}")
    args.append(str(cs_path))

    comp = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")
    check(comp.returncode == 0, "TestV161BotCustomNamesRunner compiles cleanly under csc.exe (C# 5)")
    if comp.returncode != 0:
        print(comp.stdout)
        print(comp.stderr)
        return 1

    rc_path.write_text(json.dumps({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
            "rollForward": "LatestMajor"
        }
    }), encoding="utf-8")

    shutil.copy2(REPO_DLL, bin_dir / "AiTeammate.dll")
    run = subprocess.run([
        DOTNET, "exec",
        "--additionalprobingpath", str(STS2_DIR),
        "--additionalprobingpath", str(REPO_DLL.parent),
        str(exe_dll),
    ], cwd=bin_dir, capture_output=True, text=True, encoding="utf-8", errors="replace")
    print(run.stdout)
    if run.stderr:
        print(run.stderr)
    check(run.returncode == 0, "TestV161BotCustomNamesRunner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
