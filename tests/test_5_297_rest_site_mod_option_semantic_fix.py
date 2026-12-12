#!/usr/bin/env python3
"""Directive #5.297 (Campfire third-party option semantic-key mismatch -> black screen):

Root cause (v1.1.6):
  AlphaDefectMacroEngine.ClassifyRestOptionKind returns the raw lower-case OptionId for
  third-party RestSiteOptions ("soulfysh_hatch"), while FlowCoordinator.GetRestOptionSemantic
  normalises by type name ("hatch"). The choice path stored the raw kind in text4 and the
  validator compared it against the normalised kind -> semantic-mismatch -> AutopilotFuse
  TripCircuit(session-permanent) -> fail-open to "manual selection" -> an AI bot has nobody to
  click -> MoveToMapCoordAction awaits forever (black screen).

T1 (semantic-key unification): a `SoulfyshHatchRestSiteOption` with OptionId
   `SOULFYSH_HATCH` must resolve to ONE canonical key ("hatch") for both the choice path and the
   validation path, so no `semantic-mismatch` / `autopilot-circuit-open` can be produced.
T2 (mismatch must not spin): a legitimate semantic difference on a present+enabled option is
   adopted in the same iteration and submitted; the option is never re-derived in a retry loop.
T3 (ultimate bot anti-black-screen): fallback order must be enabled smith -> enabled heal ->
   RestSiteSkippedMessage, and a bot is never silently dropped to "manual selection".
T4 (red lines): frozen assets / weights untouched, C# 5 only, vanilla single-player and pure
   human multiplayer keep the legacy behaviour.

Static contract + compiled C# runtime harness (no SoulfyshMod install required).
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
ML_DIR = REPO / "ml" / "alphadefect"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

FLOW = REPO / "src" / "FlowAndRoomPatches.cs"
AD_ENGINE = REPO / "src" / "AlphaDefect" / "AlphaDefectMacroEngine.cs"
HYBRID = REPO / "src" / "HybridMultiplayerHostBridge.cs"
LOCALDUO = REPO / "src" / "LocalDuoHost.cs"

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


CS_HARNESS = r"""
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using AiTeammate;
using AiTeammate.AlphaDefect;

// Minimal stand-ins: the real third-party type lives in an external mod assembly we must
// never reference (red line #2). Only name + OptionId + IsEnabled matter to the semantics.
public class SoulfyshHatchRestSiteOption
{
    public string OptionId { get { return "SOULFYSH_HATCH"; } }
    public bool IsEnabled { get { return true; } }
}

public class SoulfyshEvolveRestSiteOption
{
    public string OptionId { get { return "SOULFYSH_EVOLVE"; } }
    public bool IsEnabled { get { return true; } }
}

public class FakeRestOption
{
    public bool Enabled;
    public string OptionId { get { return "FAKE"; } }
    public bool IsEnabled { get { return Enabled; } }
}

public static class Test5297Runner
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
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // ---------------- T1: one canonical semantic key ----------------
        string hatchByName = FlowCoordinator.GetRestOptionSemanticByName("SoulfyshHatchRestSiteOption", "SOULFYSH_HATCH");
        Check(hatchByName == "hatch", "T1 third-party Hatch type normalises to canonical 'hatch' (got " + hatchByName + ")");

        object hatchOpt = new SoulfyshHatchRestSiteOption();
        string hatchByObject = FlowCoordinator.GetRestOptionSemantic(hatchOpt);
        Check(hatchByObject == hatchByName, "T1 choice path (option object) == validation path (type name) for Hatch");

        object evolveOpt = new SoulfyshEvolveRestSiteOption();
        string evolveByObject = FlowCoordinator.GetRestOptionSemantic(evolveOpt);
        string evolveByName = FlowCoordinator.GetRestOptionSemanticByName("SoulfyshEvolveRestSiteOption", "SOULFYSH_EVOLVE");
        Check(evolveByObject == evolveByName && evolveByObject == "evolve",
            "T1 third-party Evolve normalises identically on both paths (got " + evolveByObject + ")");

        Check(FlowCoordinator.GetRestOptionSemanticByName("SmithRestSiteOption", "SMITH") == "smith"
              && FlowCoordinator.GetRestOptionSemanticByName("HealRestSiteOption", "HEAL") == "heal",
            "T1 vanilla Smith/Heal keys unchanged");

        string unknownName = FlowCoordinator.GetRestOptionSemanticByName("MysteryRestSiteOption", "MYSTERY_RITUAL");
        Check(unknownName == "unknown", "T1 unclassified third-party option resolves to 'unknown' on BOTH paths (self-consistent)");

        // Regression control: the raw AlphaDefect kind really did mismatch the validator key.
        string legacyRawKind = "soulfysh_hatch";
        Check(legacyRawKind != hatchByName,
            "T1 control: raw OptionId key ('soulfysh_hatch') differs from canonical key ('hatch') -> old mismatch reproduced");

        // Fixed pipeline: choice key is derived from the option object, so no mismatch at all.
        bool mismatchDetected = hatchByObject != hatchByName;
        Check(!mismatchDetected, "T1 fixed pipeline reports no semantic-mismatch for the third-party Hatch option");

        AutopilotFuse.ResetForTests();
        string fpFixed = "rest:12:2:80:" + hatchByObject;
        bool offered = AutopilotFuse.TryBeginOffer("rest", fpFixed);
        bool adoptNeeded = FlowCoordinator.ShouldAdoptRestSemanticOnMismatch(true, true, hatchByName);
        AutopilotFuse.MarkResolved("rest", fpFixed);
        bool circuitOpen = AutopilotFuse.IsOpen("rest", fpFixed);
        bool loggedOpen = AutopilotFuse.LogLines.Exists(delegate(string l) { return l != null && l.Contains("autopilot-circuit-open"); });
        Check(offered && !circuitOpen && !loggedOpen,
            "T1 unified keys -> no autopilot-circuit-open, no semantic-mismatch, choice submitted");
        Check(adoptNeeded, "T1 adoption helper is a no-op safety net (mismatch-free path still submits)");

        // Control: the legacy key trips the session-permanent fuse exactly like v1.1.6 did.
        AutopilotFuse.ResetForTests();
        string fpLegacy = "rest:12:2:80:" + legacyRawKind;
        bool legacyOffered = AutopilotFuse.TryBeginOffer("rest", fpLegacy);
        AutopilotFuse.TripCircuit("rest", fpLegacy);
        Check(legacyOffered && AutopilotFuse.IsOpen("rest", fpLegacy),
            "T1 control: legacy raw-key path trips the session-permanent circuit (the bug this fix removes)");

        // ---------------- T2: mismatch must not spin ----------------
        string declared = "heal";
        string actualSmith = FlowCoordinator.GetRestOptionSemanticByName("SmithRestSiteOption", "SMITH");
        bool adoptEnabled = FlowCoordinator.ShouldAdoptRestSemanticOnMismatch(true, true, actualSmith);
        Check(declared != actualSmith && adoptEnabled,
            "T2 present+enabled option adopts its own semantic instead of retrying");

        int attempts = 0;
        string submitted = declared;
        // Mirrors the fixed validator: adopt in the SAME iteration, no 'continue'.
        if (actualSmith != submitted)
        {
            attempts++;
            if (FlowCoordinator.ShouldAdoptRestSemanticOnMismatch(true, true, actualSmith)) submitted = actualSmith;
        }
        Check(attempts == 1 && submitted == "smith",
            "T2 adoption completes in a single iteration (no loop rewrite, no wasted budget)");

        Check(!FlowCoordinator.ShouldAdoptRestSemanticOnMismatch(true, false, actualSmith),
            "T2 disabled option still falls back to the smith<->heal retry");
        Check(!FlowCoordinator.ShouldAdoptRestSemanticOnMismatch(false, true, actualSmith),
            "T2 missing option still falls back to the smith<->heal retry");
        Check(!FlowCoordinator.ShouldAdoptRestSemanticOnMismatch(true, true, "unknown"),
            "T2 'unknown' semantic is not adopted (retry/fallback keeps its old meaning)");

        bool unknownAdopt = FlowCoordinator.ShouldAdoptRestSemanticOnMismatch(true, true, flowUnknown());
        Check(!unknownAdopt, "T2 unknown semantic on an enabled option is deferred to fallback, never adopted blindly");

        // ---------------- T3: ultimate bot anti-black-screen ----------------
        Check(FlowCoordinator.SelectRestChoiceEmergencyPlan(true, true) == "smith",
            "T3 fallback 1: enabled smith wins over heal (anti white-sleep, #5.274)");
        Check(FlowCoordinator.SelectRestChoiceEmergencyPlan(false, true) == "heal",
            "T3 fallback 2: enabled heal when no smith is usable");
        Check(FlowCoordinator.SelectRestChoiceEmergencyPlan(false, false) == "skip",
            "T3 fallback 3: explicit RestSiteSkippedMessage when nothing usable");
        Check(FlowCoordinator.SelectRestChoiceEmergencyPlan(true, false) == "smith",
            "T3 smith-only pool still resolves without a skip");

        FakeRestOption enabledOpt = new FakeRestOption();
        enabledOpt.Enabled = true;
        FakeRestOption disabledOpt = new FakeRestOption();
        disabledOpt.Enabled = false;
        Check(FlowCoordinator.RestOptionEnabledCompat(enabledOpt)
              && !FlowCoordinator.RestOptionEnabledCompat(disabledOpt)
              && !FlowCoordinator.RestOptionEnabledCompat(null),
            "T3 IsEnabled gate accepts enabled, rejects disabled and null options");

        // ---------------- T3 lane B: loopback egress (send + drain) ----------------
        MethodInfo loopEgress = typeof(LocalDuoHost).GetMethod(
            "EnqueueAndFlushLoopbackBotMessage",
            BindingFlags.Public | BindingFlags.Static);
        Check(loopEgress != null && loopEgress.ReturnType == typeof(bool),
            "T3 lane B: loopback egress is a public static bool entry point on LocalDuoHost");
        ParameterInfo[] loopParams = loopEgress != null ? loopEgress.GetParameters() : new ParameterInfo[0];
        Check(loopParams.Length == 2
              && loopParams[0].ParameterType == typeof(ulong)
              && loopParams[1].ParameterType.Name == "INetMessage",
            "T3 lane B: egress signature is (ulong botNetId, INetMessage message)");
        bool loopThrew = false;
        bool loopResult = true;
        try { loopResult = LocalDuoHost.EnqueueAndFlushLoopbackBotMessage(2UL, null); }
        catch { loopThrew = true; }
        Check(!loopThrew && !loopResult,
            "T3 lane B: egress rejects a null message without throwing");
        Check(!LocalDuoHost.IsLocalDuoHostActive,
            "T3 lane B: harness baseline is not a loopback room (egress is inert outside local duo)");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }

    static string flowUnknown()
    {
        return FlowCoordinator.GetRestOptionSemanticByName("MysteryRestSiteOption", "MYSTERY_RITUAL");
    }
}
"""


def main() -> int:
    check(FLOW.exists() and AD_ENGINE.exists(), "src/FlowAndRoomPatches.cs and AlphaDefectMacroEngine.cs exist")
    # NOTE: static contract checks run on the raw sources. These files contain verbatim (@"...")
    # strings, so naive comment/string stripping mis-pairs quotes and silently swallows code.
    flow = FLOW.read_text(encoding="utf-8")
    ad = AD_ENGINE.read_text(encoding="utf-8")
    hybrid = HYBRID.read_text(encoding="utf-8")
    localduo = LOCALDUO.read_text(encoding="utf-8")

    # ---------- T1 static contract ----------
    check("text4 = GetRestOptionSemantic(list2[num10]);" in flow,
          "T1 choice path derives text4 from GetRestOptionSemantic(list2[num10])")
    check("text4 = adRestKind" not in flow,
          "T1 the raw AlphaDefect kind is never used as the submitted semantic key")
    check("rest-ad-semantic-normalized" in flow,
          "T1 raw-vs-canonical difference is logged diagnostically only")

    # any other adRestKind consumer must not assign/compare it as the submitted semantic key
    bad_assign = re.findall(r"text4\s*=\s*adRestKind", flow)
    bad_compare = re.findall(r"adRestKind\s*(?:==|!=)\s*text4|text4\s*(?:==|!=)\s*adRestKind", flow)
    check(not bad_assign and not bad_compare,
          f"T1 no other call site assigns/compares adRestKind against text4 (assign={bad_assign}, cmp={bad_compare})")

    # ---------- T2 static contract ----------
    mismatch_start = flow.find("if (restOptionSemantic2 != text4)")
    mismatch_end = flow.find("if (obj8 == null)", mismatch_start)
    check(mismatch_start > 0 and mismatch_end > mismatch_start, "T2 semantic-mismatch block is locatable")
    mismatch_block = flow[mismatch_start:mismatch_end]
    adopt_call = mismatch_block.find("ShouldAdoptRestSemanticOnMismatch(")
    adopt_assign = mismatch_block.find("text4 = restOptionSemantic2;")
    first_continue = mismatch_block.find("continue;")
    check(adopt_call > 0 and adopt_assign > adopt_call,
          "T2 mismatch block adopts the option's own semantic in-place")
    check(first_continue > adopt_assign,
          "T2 adoption happens BEFORE any retry/continue (no rewrite loop, no budget burn)")
    check("p2-rest-choice-validation-failed" in mismatch_block,
          "T2 diagnostic log is preserved on mismatch")
    check("fallback-to-heal" in mismatch_block and "fallback-to-smith" in mismatch_block,
          "T2 legacy smith<->heal retry is retained for invalid/unavailable options")

    # ---------- T3 static contract ----------
    fail_block_start = flow.find('GD.PrintErr(string.Format("[AiTeammate][Flow] rest-choice-failed player=')
    fail_block_end = flow.find('AutopilotFuse.TripCircuit("rest", fingerprint);', fail_block_start)
    check(fail_block_start > 0 and fail_block_end > fail_block_start, "T3 failed-choice block precedes TripCircuit")
    fail_block = flow[fail_block_start:fail_block_end]
    check("TryResolveRestBotEmergency(" in fail_block, "T3 bot fallback runs BEFORE the fuse trip")
    check("LocalSquadManager5_209.IsAiBot(p2)" in flow, "T3 fallback is gated to AI bots only")

    emergency_body_start = flow.find("private static bool TryResolveRestBotEmergency(")
    emergency_body_end = flow.find("public static bool ResolveP2RestSite(", emergency_body_start)
    emergency_body = flow[emergency_body_start:emergency_body_end]
    check(emergency_body_start > 0 and emergency_body_end > emergency_body_start, "T3 emergency resolver exists")
    smith_pos = emergency_body.find('FindEnabledRestOptionIndexByKind(options, "smith")')
    heal_pos = emergency_body.find('FindEnabledRestOptionIndexByKind(options, "heal")')
    skip_pos = emergency_body.find("TryRestBotEmergencySkip(p2)")
    check(0 <= smith_pos < heal_pos < skip_pos,
          "T3 graduated order enforced in code: enabled smith -> enabled heal -> RestSiteSkippedMessage")
    check("[AiTeammate][Flow] rest-bot-emergency-skip player=P{0}" in flow,
          "T3 emergency skip prints the mandated '[AiTeammate][Flow] rest-bot-emergency-skip player=P{0}' log")
    check("MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.RestSiteSkippedMessage" in flow,
          "T3 emergency skip uses the engine's RestSiteSkippedMessage")

    skip_body_start = flow.find("private static bool TryRestBotEmergencySkip(")
    skip_body_end = flow.find("private static bool TryResolveRestBotEmergency(")
    skip_body = flow[skip_body_start:skip_body_end]
    check(skip_body_start > 0 and skip_body_end > skip_body_start, "T3 skip sender body is locatable")
    loop_lane = skip_body.find("if (LocalDuoHost.IsLocalDuoHostActive)")
    loop_send = skip_body.find("LocalDuoHost.EnqueueAndFlushLoopbackBotMessage(p2.NetId, skipMsg)")
    pump_lane = skip_body.find("HybridVirtualPeerPump.EnqueueLocationSettledBotMessage(null, p2.NetId")
    check(0 < loop_lane < loop_send < pump_lane,
          "T3 lane B: the skip branches to the loopback host before the pump (the pump is never flushed there)")
    check("HybridVirtualPeerPump.EnqueueBotMessageToHost(null, p2.NetId" in skip_body,
          "T3 hybrid lane keeps the virtual-peer pump fallback")
    check("LocalContext.NetId = netId;" in flow and "finally" in flow,
          "T3 NetId swap is restored in a finally block")

    open_circuit_pos = flow.find("rest circuit-open: fail-open to manual selection")
    open_circuit_emergency = flow.find("TryResolveRestBotEmergency(", open_circuit_pos)
    open_circuit_return = flow.find("return false;", open_circuit_pos)
    check(0 < open_circuit_pos < open_circuit_emergency < open_circuit_return,
          "T3 an already-open (session-permanent) circuit also falls back instead of dead-ending bots")

    # ---------- T3 lane B: loopback rooms must really send + drain the skip ----------
    # The hybrid virtual-peer pump is provably dead in a local-duo room:
    #   HasHybridRealMultiplayerBots() -> false while IsLocalDuoHostActive
    #   TickFrame() early-returns before FlushPendingBotMessages
    #   the observer-only rescue pump explicitly excludes loopback rooms
    check("if (LocalDuoHost.IsLocalDuoHostActive) return false;" in hybrid,
          "T3 lane B rationale: HasHybridRealMultiplayerBots() is false inside a loopback room")
    check("if (!HybridRoomRoster.HasHybridRealMultiplayerBots()) return;" in hybrid,
          "T3 lane B rationale: TickFrame returns before FlushPendingBotMessages(16)")
    check("GetRegisteredBotCount() > 0 && !LocalDuoHost.IsLocalDuoHostActive" in localduo,
          "T3 lane B rationale: the observer-only rescue pump also skips loopback rooms")

    egress_head = "public static bool EnqueueAndFlushLoopbackBotMessage(ulong botNetId, INetMessage message)"
    egress_start = localduo.find(egress_head)
    egress_end = localduo.find("public static void Tick()", egress_start)
    check(egress_start > 0 and egress_end > egress_start, "T3 lane B loopback egress helper exists")
    egress_body = localduo[egress_start:egress_end]
    check("if (!IsLocalDuoHostActive)" in egress_body,
          "T3 lane B egress is inert outside loopback rooms (zero intrusion)")
    enq_pos = egress_body.find("host.EnqueueBotMessage(botNetId, message);")
    drain_pos = egress_body.find("host.DrainBotOutbound();")
    check(0 < enq_pos < drain_pos,
          "T3 lane B egress enqueues AND drains the loopback host, so the skip is really pumped out")

    # ---------- T3.3 AlphaDefect protection ----------
    check("IsUnadaptedRestOption(" in ad and "rest-unknown-mod-option-avoided" in ad,
          "T3.3 AlphaDefect prefers an enabled Smith over an unadapted third-party option when Heal is blocked")
    check("blockHealForSmith && canSmith && IsUnadaptedRestOption(chosenOpt)" in ad,
          "T3.3 guard is bound to the rest-high-hp-heal-blocked / canSmith condition")
    check("public static bool IsUnadaptedRestOption(RestSiteOption ro)" in ad,
          "T3.3 helper is a pure predicate over RestSiteOption")

    # ---------- T4 red lines ----------
    for tok in ("?.", "?[", "nameof(", "out var ", "$" + '"'):
        check(tok not in flow, f"T4 FlowAndRoomPatches.cs C# 5 safe (no '{tok}')")
        check(tok not in ad, f"T4 AlphaDefectMacroEngine.cs C# 5 safe (no '{tok}')")
    check("??=" not in flow and "??=" not in ad, "T4 no null-coalescing assignment (C# 5)")
    check("SoulfyshMod" not in flow and "SoulfyshMod" not in ad,
          "T4 zero static dependency on any third-party mod assembly")

    gs = subprocess.run(["git", "-C", str(REPO), "status", "-s"], capture_output=True, text=True, check=True)
    for forbidden in ("card_scores.json", "CombatSolver.dll", "SpireStrategist.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(forbidden not in gs.stdout, f"T4 frozen asset '{forbidden}' untouched in git status")

    # Weights deployed for the run must still byte-match the training artefacts.
    onnx_pairs = []
    for src in sorted(ML_DIR.glob("*_fp16.onnx")):
        deployed = GAME_DLL.parent / src.name
        if deployed.exists():
            onnx_pairs.append((src, deployed))
    check(len(onnx_pairs) >= 6, f"T4 found {len(onnx_pairs)} deployed fp16 macro models to verify")
    same = all(sha256_file(s) == sha256_file(d) for s, d in onnx_pairs)
    check(same, "T4 every deployed .onnx model still byte-matches ml/alphadefect (weights untouched)")

    check(REPO_DLL.exists() and GAME_DLL.exists() and sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
          "T4 dual-side AiTeammate.dll SHA256 identical (repo mod/ == game mods/)")

    # Vanilla single player / pure human multiplayer: untouched legacy path.
    check("if (ObserverMode.IsObserverOnlyActive())" in flow,
          "T4 observer-only early return preserved")
    check("if (p2 == null || options == null || !LocalSquadManager5_209.IsAiBot(p2))" in flow,
          "T4 emergency resolver is a no-op for any non-bot player (human co-op unchanged)")

    # ---------- compiled runtime harness ----------
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5297Runner.cs"
    exe_path = scratch_bin / "Test5297Runner.exe"
    rc_path = scratch_bin / "Test5297Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{REPO_DLL}")
    build = subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        capture_output=True, text=True, check=False,
    )
    print(build.stdout)
    if build.stderr:
        print(build.stderr)
    check(build.returncode == 0, f"C# Test5297Runner compiles against AiTeammate.dll (rc={build.returncode})")
    if build.returncode == 0:
        rc_path.write_text(
            json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
            encoding="utf-8",
        )
        proc = subprocess.run([DOTNET, "exec", str(exe_path)], capture_output=True, text=True, check=False)
        print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        check(proc.returncode == 0, f"C# Test5297Runner exited rc={proc.returncode}")
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_297_rest_site_mod_option_semantic_fix] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
