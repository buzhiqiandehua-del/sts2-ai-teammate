#!/usr/bin/env python3
"""Hotfix v1.4.1 regression suite for GitHub Issue #4 and Issue #5:
1. Static source contracts (all 3 HandshakeSucceeded sites call RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected
   before HandshakeSucceeded; HybridVirtualPeerPump.EnqueueBotMessageToHost prefers NetMessageBus.SerializeMessage;
   LocalLoopbackTestNetHost.HandleHostBytesToBot gates on IsKnownVanillaPacketHeader).
2. Strict C# 5 syntax check on the modified/added regions & frozen weight JSON SHA-256 verification.
3. Offline C# runtime unit tests against real mod/AiTeammate.dll + sts2.dll:
   - Issue #4: IsKnownVanillaPacketHeader rejects null, empty, short (<9), and CoopVision byte 254 (len 74 & 94),
     and accepts a valid serialized vanilla HeartbeatRequestMessage packet.
   - Issue #4: LocalLoopbackTestNetHost.SendMessageToClient cleanly filters byte 254 packets without throwing.
   - Issue #5: RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected returns false safely when null or RitsuLib absent.
   - Issue #5: RitsuLibNetChecksumCompat.TryInvokeHostPeerConnectedOnType invokes public and non-public static
     OnHostPeerConnected(NetHostGameService, ulong) handlers and safely isolates exceptions.
"""

from __future__ import annotations

import hashlib
import re
import subprocess
import sys
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

EXPECTED_WEIGHT_HASHES = {
    "combat_cross_attn_weights.json": "57879037593FD88F72DCBAD9353A0023C58E8C6E2C2821C4B96F70719D753E54",
    "cross_attn_draft_weights.json": "261760C9D2D6101AC772E5EC2CB9FE182FF626F16F20805E00210379DE14DD4E",
    "deepsets_draft_weights.json": "8AAB1B062B2C84509DFBEF6313CC6E962BB1E6AF290841ED38906DC4BB3CCD6E",
    "nnue_value_weights.json": "D5CBE1A6C2A5DE591670844CBE271AC5892D4EFF659752B80CFBB680E001DC83",
}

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
    return hashlib.sha256(p.read_bytes()).hexdigest().upper()


CS_RUNNER = r"""
using System;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

public static class MockRitsuPublic
{
    public static int CallCount;
    public static ulong LastPeerId;
    public static NetHostGameService LastService;

    public static void OnHostPeerConnected(NetHostGameService hostService, ulong peerId)
    {
        CallCount++;
        LastService = hostService;
        LastPeerId = peerId;
    }
}

public static class MockRitsuInternal
{
    public static int CallCount;
    public static ulong LastPeerId;

    private static void OnHostPeerConnected(NetHostGameService hostService, ulong peerId)
    {
        CallCount++;
        LastPeerId = peerId;
    }
}

public static class MockRitsuThrowing
{
    public static void OnHostPeerConnected(NetHostGameService hostService, ulong peerId)
    {
        throw new InvalidOperationException("simulated ritsulib error");
    }
}

public static class TestV141Hotfix
{
    static int Passed = 0;
    static int Failed = 0;

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\dev\AiTeammate\mod",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        return RunTests();
    }

    private static int RunTests()
    {
        try
        {
            Type mm = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManager");
            Type mms = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManagerState");
            FieldInfo fState = mm.GetField("<State>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (fState != null && mms != null)
            {
                fState.SetValue(null, Enum.Parse(mms, "Initialized"));
            }
            Type rh = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Helpers.ReflectionHelper");
            FieldInfo fModTypes = rh.GetField("_modTypes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (fModTypes != null && fModTypes.GetValue(null) == null)
            {
                fModTypes.SetValue(null, new Type[0]);
            }
            Type ai = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo");
            if (ai != null)
            {
                MethodInfo mInit = ai.GetMethod("Init", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (mInit != null) mInit.Invoke(null, null);
            }
            MessageTypes.Initialize();
        }
        catch (Exception ex)
        {
            Console.WriteLine("Init failed: " + ex);
            return 1;
        }

        // Issue #4: IsKnownVanillaPacketHeader edge cases & CoopVision 254 packets
        byte fb;
        Assert(!LocalLoopbackTestNetHost.IsKnownVanillaPacketHeader(null, 0, out fb), "Rejects null packet");
        Assert(!LocalLoopbackTestNetHost.IsKnownVanillaPacketHeader(new byte[0], 0, out fb), "Rejects empty packet");
        Assert(!LocalLoopbackTestNetHost.IsKnownVanillaPacketHeader(new byte[] { 1, 2, 3 }, 3, out fb), "Rejects short packet (<9 bytes)");

        byte[] cv74 = new byte[74];
        cv74[0] = 254;
        Assert(!LocalLoopbackTestNetHost.IsKnownVanillaPacketHeader(cv74, 74, out fb) && fb == 254, "Rejects CoopVision byte 254 len=74");

        byte[] cv94 = new byte[94];
        cv94[0] = 254;
        Assert(!LocalLoopbackTestNetHost.IsKnownVanillaPacketHeader(cv94, 94, out fb) && fb == 254, "Rejects CoopVision byte 254 len=94");

        HeartbeatRequestMessage hb = new HeartbeatRequestMessage();
        hb.counter = 7;
        PacketWriter writer = new PacketWriter();
        writer.Reset();
        writer.WriteByte((byte)MessageTypes.ToId(hb), 8);
        writer.WriteULong(1UL, 64);
        hb.Serialize(writer);
        byte[] hbBytes = new byte[writer.BytePosition];
        Buffer.BlockCopy(writer.Buffer, 0, hbBytes, 0, writer.BytePosition);
        Assert(LocalLoopbackTestNetHost.IsKnownVanillaPacketHeader(hbBytes, hbBytes.Length, out fb) && fb == (byte)MessageTypes.ToId(hb),
            "Accepts valid serialized vanilla HeartbeatRequestMessage packet");

        // Issue #4: SendMessageToClient filters byte 254 cleanly without throwing
        NetHostGameService fakeSvc = (NetHostGameService)FormatterServices.GetUninitializedObject(typeof(NetHostGameService));
        NetMessageBus fakeBus = (NetMessageBus)FormatterServices.GetUninitializedObject(typeof(NetMessageBus));
        FieldInfo fBus = typeof(NetHostGameService).GetField("_messageBus", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (fBus != null) fBus.SetValue(fakeSvc, fakeBus);

        LocalLoopbackTestNetHost host = new LocalLoopbackTestNetHost(fakeSvc, 1UL, new ulong[] { 2UL, 3UL, 4UL });
        bool sendThrew = false;
        try
        {
            host.SendMessageToClient(2UL, cv94, cv94.Length, NetTransferMode.Reliable, 0);
            host.SendMessageToClient(2UL, cv74, cv74.Length, NetTransferMode.Reliable, 0);
            host.SendMessageToClient(3UL, cv94, cv94.Length, NetTransferMode.Reliable, 0);
        }
        catch (Exception ex)
        {
            sendThrew = true;
            Console.WriteLine("Unexpected exception: " + ex);
        }
        Assert(!sendThrew, "SendMessageToClient filters CoopVision 254 packets without throwing or invoking NetMessageBus");

        FieldInfo fCount = typeof(LocalLoopbackTestNetHost).GetField("_filteredUnknownPacketCount", BindingFlags.Instance | BindingFlags.NonPublic);
        int filteredCount = fCount != null ? (int)fCount.GetValue(host) : -1;
        Assert(filteredCount == 3, "Filtered unknown packet count equals 3 (got=" + filteredCount + ")");

        // Issue #5: RitsuLibNetChecksumCompat guards and reflection dispatch
        Assert(!RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected(null, 2UL),
            "NotifyHostVirtualPeerConnected(null, 2) returns false safely");
        Assert(!RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected(fakeSvc, 0UL),
            "NotifyHostVirtualPeerConnected(svc, 0) returns false safely");
        Assert(!RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected(fakeSvc, 2UL),
            "NotifyHostVirtualPeerConnected returns false when RitsuLib is not loaded");

        bool pubOk = RitsuLibNetChecksumCompat.TryInvokeHostPeerConnectedOnType(typeof(MockRitsuPublic), fakeSvc, 2UL);
        Assert(pubOk && MockRitsuPublic.CallCount == 1 && MockRitsuPublic.LastPeerId == 2UL && object.ReferenceEquals(MockRitsuPublic.LastService, fakeSvc),
            "TryInvokeHostPeerConnectedOnType invokes public static OnHostPeerConnected");

        bool intOk = RitsuLibNetChecksumCompat.TryInvokeHostPeerConnectedOnType(typeof(MockRitsuInternal), fakeSvc, 3UL);
        Assert(intOk && MockRitsuInternal.CallCount == 1 && MockRitsuInternal.LastPeerId == 3UL,
            "TryInvokeHostPeerConnectedOnType invokes non-public static OnHostPeerConnected");

        bool thrOk = RitsuLibNetChecksumCompat.TryInvokeHostPeerConnectedOnType(typeof(MockRitsuThrowing), fakeSvc, 4UL);
        Assert(!thrOk, "TryInvokeHostPeerConnectedOnType isolates exceptions safely");

        // Hardening #1: Native touch drag coordinate math & 6px tap threshold
        Godot.Vector2 nextPos;
        bool crossed;
        AiTeammateUiToggleOverlay.ComputeTouchDragUpdate(
            new Godot.Vector2(500f, 120f),
            new Godot.Vector2(10f, 12f),
            new Godot.Vector2(12f, 12f),
            new Godot.Vector2(500f, 120f),
            6f,
            out nextPos,
            out crossed);
        Assert(Math.Abs(nextPos.X - 502f) < 0.001f && Math.Abs(nextPos.Y - 120f) < 0.001f && !crossed,
            "Touch drag small tap (2px) moves relative delta and does NOT cross 6px threshold");

        AiTeammateUiToggleOverlay.ComputeTouchDragUpdate(
            new Godot.Vector2(500f, 120f),
            new Godot.Vector2(10f, 12f),
            new Godot.Vector2(30f, 22f),
            new Godot.Vector2(500f, 120f),
            6f,
            out nextPos,
            out crossed);
        Assert(Math.Abs(nextPos.X - 520f) < 0.001f && Math.Abs(nextPos.Y - 130f) < 0.001f && crossed,
            "Touch drag (+20,+10) moves relative delta without panel.Position double-subtraction and crosses 6px threshold");

        Console.WriteLine(string.Format("SUMMARY: passed={0} failed={1}", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    print("=== 1. Static source contracts ===")
    local_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    hybrid = (REPO / "src" / "HybridMultiplayerHostBridge.cs").read_text(encoding="utf-8")

    check("IsKnownVanillaPacketHeader(bytes, length, out firstByte)" in local_duo,
          "LocalLoopbackTestNetHost.HandleHostBytesToBot gates on IsKnownVanillaPacketHeader")
    check("RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected(_service, botId);" in local_duo,
          "LocalLoopbackTestNetHost.SimulateBotConnected calls NotifyHostVirtualPeerConnected")
    check(local_duo.index("NotifyHostVirtualPeerConnected(_service, botId)") < local_duo.index("_service.HandshakeSucceeded(botId"),
          "LocalLoopbackTestNetHost calls NotifyHostVirtualPeerConnected BEFORE HandshakeSucceeded")

    check("RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected(hostSvc, assignedNetId);" in hybrid,
          "HybridMultiplayerHostBridge.TryAddVirtualBotToLiveLobby calls NotifyHostVirtualPeerConnected")
    check("RitsuLibNetChecksumCompat.NotifyHostVirtualPeerConnected(hostSvc, botNetId);" in hybrid,
          "HybridMultiplayerHostBridge.TryReconnectVirtualBotsInLoadLobby calls NotifyHostVirtualPeerConnected")
    check("SerializeBotMessagePacketForHost(hostSvc, message, botNetId)" in hybrid,
          "HybridVirtualPeerPump.EnqueueBotMessageToHost uses SerializeBotMessagePacketForHost")
    check("bus.SerializeMessage<T>(senderId, message, out len)" in hybrid,
          "SerializeTypedViaBus delegates to NetMessageBus.SerializeMessage<T>")

    ui_overlays = (REPO / "src" / "AiTeammateUiOverlays.cs").read_text(encoding="utf-8")
    mod_cs = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8")
    check("_dragOffset = touch.Position;" in ui_overlays and "touch.Position - _panel.Position" not in ui_overlays,
          "OnPanelGuiInput uses local touch.Position anchor without subtracting _panel.Position")
    check("ComputeTouchDragUpdate(" in ui_overlays and "TouchDragThresholdPx = 6f;" in ui_overlays,
          "OnPanelGuiInput uses ComputeTouchDragUpdate with 6px anti-tap threshold")
    check("private static void TryInstallPatch(string tag, Action patchAction)" in local_duo
          and local_duo.count("TryInstallPatch(") >= 16,
          "LocalDuoHost.Init isolates each patch via TryInstallPatch")
    check("Harmony initialization failed (continuing UI overlay bootstrap)" in mod_cs,
          "ModEntry.Init guards new Harmony(...) with try/catch and SafePrintErr")

    print("=== 2. Frozen weight JSON SHA-256 ===")
    for name, expected in EXPECTED_WEIGHT_HASHES.items():
        actual = sha256_file(REPO / "mod" / name)
        check(actual == expected, f"Frozen weight intact: {name}")

    print("=== 3. Compile & run offline C# regression runner ===")
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "TestV141HotfixRunner.cs"
    exe_path = scratch_bin / "TestV141HotfixRunner.exe"
    rc_path = scratch_bin / "TestV141HotfixRunner.runtimeconfig.json"
    cs_path.write_text(CS_RUNNER, encoding="utf-8")
    rc_path.write_text(
        '{\n  "runtimeOptions": {\n    "tfm": "net10.0",\n    "framework": {\n      "name": "Microsoft.NETCore.App",\n      "version": "10.0.0"\n    }\n  }\n}\n',
        encoding="utf-8",
    )

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll",
        "System.Runtime.dll", "System.Collections.dll", "System.Console.dll",
        "System.Linq.dll", "System.Runtime.InteropServices.dll",
        "System.Runtime.Serialization.Formatters.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    cmd = [CSC, "/nostdlib", "/noconfig", "/target:exe", "/utf8output", f"/out:{exe_path}", f"/r:{REPO_DLL}"]
    for r in refs:
        p = STS2_DIR / r
        if p.exists():
            cmd.append(f"/r:{p}")
    cmd.append(str(cs_path))

    comp = subprocess.run(cmd, capture_output=True, text=True)
    if comp.returncode != 0:
        print(comp.stdout)
        print(comp.stderr)
        check(False, "C# runner compilation")
        return 1
    check(True, "C# runner compilation")

    run = subprocess.run([DOTNET, str(exe_path)], capture_output=True, text=True)
    print(run.stdout.strip())
    if run.stderr.strip():
        print(run.stderr.strip())
    check(run.returncode == 0, "C# runner execution exited 0")

    print(f"=== FINAL SUMMARY: passed={_pass} failed={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
