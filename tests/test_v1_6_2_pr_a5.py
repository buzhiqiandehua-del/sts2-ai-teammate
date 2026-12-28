#!/usr/bin/env python3
"""Directive v1.6.2 PR-A5 offline verification suite.

Covers all 3 PR-A5 tasks + engineering redlines:
1. Task 1 (P0) Enchantment legality Fail-Closed & mod compatibility:
   - DeckSynergyEvaluator.CanEnchantCardFallback returns false for null, already-enchanted cards,
     third-party mod enchantments, and unknown vanilla enchantments (Fail-Closed).
   - CardSelectFromDeckForEnchantmentPatch.CanEnchantTargetStrict rejects Curse/Status/Quest,
     missing/throwing CanEnchant reflection objects, and accepts legal targets only.
   - CardSelectFromDeckForEnchantmentPatch.IsThirdPartyEnchantment distinguishes third-party
     assemblies from sts2.dll vanilla EnchantmentModel assembly.
   - LocalDuoHost NDeckEnchantSelectScreen guards sc <= -9998.0 and refuses to force-click cards[0].
2. Task 2 (P0/P1) RestSite auto-smith & Hextech mod compatibility:
   - HybridVirtualPeerPump.ShouldExpireLocationSettledItemPure never expires RestSiteOptionChosen
     on the 15s timeout (only RunGen / TotalFloor mismatch).
   - HybridVirtualPeerPump.ResolveLiveRestSiteOptionIndex refreshes shifted optionIndex when a
     mod inserts options before vanilla Heal/Smith.
   - HybridMultiplayerHostBridge.TryReplyRestSiteSkippedForVirtualBot defers instead of
     overwriting when bot has in-flight RestSiteOptionChosen or FromDeckForUpgrade.
   - LocalDuoHost.TryTakeP2PendingChoice matches expectedSourceFamily first, preventing stale
     Hextech/event non-combat entries from hijacking FromDeckForUpgrade via raw FIFO.
   - RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState removes the 86.0 co-op hard floor:
     at hpRatio 0.60..0.75 with a high-value upgrade Smith wins; at hpRatio <= 0.40 Heal still wins.
   - RestSiteDecisionEvaluator.NormalizeKind does not misclassify SmithForgeRestSiteOption as smith.
3. Task 3 (Infra) scripts/headless_climb_runner.py:
   - _should_restart_exited_worker returns False on normal exit (code == 0) once assigned runs
     complete or 'Batch complete' is printed, while still restarting crashes / early exits.
4. Engineering redlines:
   - 3x AiTeammate.dll SHA-256 identical.
   - Zero diff on mod/*.json.
"""

from __future__ import annotations

import hashlib
import importlib.util
import json
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Runs;

// Third-party (non-sts2.dll) EnchantmentModel subclass for Fail-Closed tests
public sealed class HextechCustomEnchantment : EnchantmentModel
{
    public override bool CanEnchantCardType(CardType cardType)
    {
        return cardType == CardType.Attack;
    }
}

public sealed class ThrowingReflectEnchant
{
    public bool CanEnchant(CardModel c) { throw new InvalidOperationException("mod crash"); }
}

public sealed class MissingCanEnchantReflect
{
}

public sealed class SelectiveReflectEnchant
{
    public bool Allow;
    public bool CanEnchant(CardModel c) { return Allow; }
}

public sealed class HextechAugmentRestSiteOption
{
    public bool IsEnabled { get { return true; } }
    public string OptionId { get { return "HEXTECH_AUGMENT"; } }
}

public sealed class SmithForgeRestSiteOption
{
    public bool IsEnabled { get { return true; } }
    public string OptionId { get { return "SMITH_FORGE"; } }
}

public sealed class HealRestSiteOption
{
    public bool IsEnabled { get { return true; } }
    public string OptionId { get { return "HEAL"; } }
}

public sealed class SmithRestSiteOption
{
    public bool IsEnabled { get { return true; } }
    public string OptionId { get { return "SMITH"; } }
}

public static class TestV162PrA5Runner
{
    public static int Main(string[] args)
    {
        string modDir = args[0];
        string stsDir = args[1];
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string p1 = Path.Combine(modDir, dllName);
            if (File.Exists(p1)) return Assembly.LoadFrom(p1);
            string p2 = Path.Combine(stsDir, dllName);
            if (File.Exists(p2)) return Assembly.LoadFrom(p2);
            return null;
        };
        Type t = typeof(TestV162PrA5Runner).Assembly.GetType("RunnerBody");
        MethodInfo m = t.GetMethod("RunAll", BindingFlags.Public | BindingFlags.Static);
        return (int)m.Invoke(null, null);
    }
}

public static class RunnerBody
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static CardModel MakeCardOfType(string fullTypeName, EnchantmentModel existingEnchantment)
    {
        Assembly stsAsm = typeof(CardModel).Assembly;
        Type ct = stsAsm.GetType(fullTypeName);
        if (ct == null) return null;
        CardModel card = (CardModel)FormatterServices.GetUninitializedObject(ct);
        if (existingEnchantment != null)
        {
            FieldInfo fEnch = typeof(CardModel).GetField("<Enchantment>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? typeof(CardModel).GetField("_enchantment", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fEnch != null)
            {
                fEnch.SetValue(card, existingEnchantment);
            }
        }
        return card;
    }

    static EnchantmentModel MakeVanillaEnchantment(string shortTypeName)
    {
        Assembly stsAsm = typeof(EnchantmentModel).Assembly;
        Type[] types = stsAsm.GetTypes();
        for (int i = 0; i < types.Length; i++)
        {
            Type t = types[i];
            if (typeof(EnchantmentModel).IsAssignableFrom(t) && !t.IsAbstract
                && string.Equals(t.Name, shortTypeName, StringComparison.OrdinalIgnoreCase))
            {
                return (EnchantmentModel)FormatterServices.GetUninitializedObject(t);
            }
        }
        return null;
    }

    static NetHostGameService MakeFakeHostSvc()
    {
        NetHostGameService svc = (NetHostGameService)FormatterServices.GetUninitializedObject(typeof(NetHostGameService));
        PropertyInfo pConn = typeof(NetHostGameService).GetProperty("IsConnected", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (pConn != null && pConn.SetMethod != null)
        {
            pConn.SetMethod.Invoke(svc, new object[] { true });
        }
        else
        {
            FieldInfo fConn = typeof(NetHostGameService).GetField("<IsConnected>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? typeof(NetHostGameService).GetField("_isConnected", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fConn != null) fConn.SetValue(svc, true);
        }
        return svc;
    }

    public static int RunAll()
    {
        // ====================================================================
        // Task 1: Enchantment legality Fail-Closed & Mod Compatibility
        // ====================================================================
        EnchantmentModel sharpVanilla = MakeVanillaEnchantment("Sharp");
        EnchantmentModel deprecatedVanilla = MakeVanillaEnchantment("DeprecatedEnchantment")
            ?? MakeVanillaEnchantment("Clone");
        EnchantmentModel thirdPartyEnch = (EnchantmentModel)FormatterServices.GetUninitializedObject(typeof(HextechCustomEnchantment));

        // Find a real Attack CardModel subclass & a Curse CardModel subclass in sts2.dll
        CardModel strikeCard = null;
        CardModel curseCard = null;
        Type[] allTypes = typeof(CardModel).Assembly.GetTypes();
        for (int i = 0; i < allTypes.Length; i++)
        {
            Type ct = allTypes[i];
            if (!typeof(CardModel).IsAssignableFrom(ct) || ct.IsAbstract) continue;
            if (strikeCard == null && ct.Name == "StrikeIronclad")
            {
                strikeCard = (CardModel)FormatterServices.GetUninitializedObject(ct);
            }
            if (curseCard == null && (ct.Name == "Regret" || ct.Name == "Injury" || ct.Name == "Clumsy" || ct.Name == "AscendersBane"))
            {
                CardModel cand = (CardModel)FormatterServices.GetUninitializedObject(ct);
                try { if (cand.Type == CardType.Curse) curseCard = cand; } catch { }
            }
            if (strikeCard != null && curseCard != null) break;
        }
        Check(strikeCard != null && sharpVanilla != null, "T1.0 Located vanilla StrikeIronclad & Sharp enchantment in sts2.dll");

        // 1A. CanEnchantCardFallback: null inputs -> false
        Check(!DeckSynergyEvaluator.CanEnchantCardFallback(null, sharpVanilla),
            "T1.1a CanEnchantCardFallback(null, sharp) == false");
        Check(!DeckSynergyEvaluator.CanEnchantCardFallback(strikeCard, null),
            "T1.1b CanEnchantCardFallback(card, null) == false");

        // 1B. CanEnchantCardFallback: already enchanted card -> false
        CardModel enchantedStrike = MakeCardOfType(strikeCard.GetType().FullName, sharpVanilla);
        Check(enchantedStrike != null && enchantedStrike.Enchantment != null,
            "T1.2a Constructed already-enchanted CardModel fixture");
        Check(!DeckSynergyEvaluator.CanEnchantCardFallback(enchantedStrike, sharpVanilla),
            "T1.2b CanEnchantCardFallback returns false for already-enchanted card");

        // 1C. CanEnchantCardFallback: third-party mod enchantment -> false (Fail-Closed)
        Check(!DeckSynergyEvaluator.CanEnchantCardFallback(strikeCard, thirdPartyEnch),
            "T1.3 CanEnchantCardFallback returns false for third-party EnchantmentModel (Fail-Closed)");

        // 1D. CanEnchantCardFallback: unknown/deprecated vanilla enchantment -> false (no longer return true)
        if (deprecatedVanilla != null)
        {
            Check(!DeckSynergyEvaluator.CanEnchantCardFallback(strikeCard, deprecatedVanilla),
                "T1.4 CanEnchantCardFallback returns false for unknown vanilla enchantment (" + deprecatedVanilla.GetType().Name + ")");
        }

        // 1E. IsThirdPartyEnchantment & CanEnchantTargetStrict
        Check(FlowPatches.CardSelectFromDeckForEnchantmentPatch.IsThirdPartyEnchantment(thirdPartyEnch),
            "T1.5a IsThirdPartyEnchantment returns true for third-party assembly enchantment");
        Check(!FlowPatches.CardSelectFromDeckForEnchantmentPatch.IsThirdPartyEnchantment(sharpVanilla),
            "T1.5b IsThirdPartyEnchantment returns false for vanilla sts2.dll enchantment");
        Check(!FlowPatches.CardSelectFromDeckForEnchantmentPatch.CanEnchantTargetStrict(new ThrowingReflectEnchant(), strikeCard),
            "T1.6a CanEnchantTargetStrict Fail-Closed when CanEnchant throws");
        Check(!FlowPatches.CardSelectFromDeckForEnchantmentPatch.CanEnchantTargetStrict(new MissingCanEnchantReflect(), strikeCard),
            "T1.6b CanEnchantTargetStrict Fail-Closed when CanEnchant method is missing");
        Check(FlowPatches.CardSelectFromDeckForEnchantmentPatch.CanEnchantTargetStrict(new SelectiveReflectEnchant { Allow = true }, strikeCard),
            "T1.6c CanEnchantTargetStrict returns true when CanEnchant returns true on valid card");
        Check(!FlowPatches.CardSelectFromDeckForEnchantmentPatch.CanEnchantTargetStrict(new SelectiveReflectEnchant { Allow = false }, strikeCard),
            "T1.6d CanEnchantTargetStrict returns false when CanEnchant returns false");
        if (curseCard != null)
        {
            Check(!FlowPatches.CardSelectFromDeckForEnchantmentPatch.CanEnchantTargetStrict(new SelectiveReflectEnchant { Allow = true }, curseCard),
                "T1.6e CanEnchantTargetStrict explicitly excludes Curse cards even if CanEnchant returns true");
        }

        // ====================================================================
        // Task 2: RestSite Scoring, NormalizeKind, Queue Expiration, Index Refresh, FIFO Cross-Talk
        // ====================================================================
        // 2A. NormalizeKind rejects SmithForgeRestSiteOption
        Check(RestSiteDecisionEvaluator.NormalizeKind("SmithForgeRestSiteOption") == "unknown",
            "T2.1a NormalizeKind('SmithForgeRestSiteOption') == 'unknown' (not 'smith')");
        Check(RestSiteDecisionEvaluator.NormalizeKind("HealAuraRestSiteOption") == "unknown",
            "T2.1b NormalizeKind('HealAuraRestSiteOption') == 'unknown' (not 'heal')");
        Check(RestSiteDecisionEvaluator.NormalizeKind("SmithRestSiteOption") == "smith",
            "T2.1c NormalizeKind('SmithRestSiteOption') == 'smith'");
        Check(RestSiteDecisionEvaluator.NormalizeKind("HealRestSiteOption") == "heal",
            "T2.1d NormalizeKind('HealRestSiteOption') == 'heal'");
        Check(RestSiteDecisionEvaluator.NormalizeKind("smith") == "smith"
            && RestSiteDecisionEvaluator.NormalizeKind("heal") == "heal",
            "T2.1e NormalizeKind exact canonical tokens unchanged");

        // 2B. RestSiteDecisionEvaluator co-op smooth scoring (no 86.0 hard floor)
        RestSiteState coopSt = new RestSiteState { TeammateExists = true };
        double smithHigh = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", coopSt, 0.65, 0.85, 5, 18.0, false, 52, 0, 28, 24, true); // 88.0
        double smithMid = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", coopSt, 0.60, 0.85, 5, 10.0, false, 48, 0, 32, 24, true);  // 80.0
        double healAt60 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", coopSt, 0.60, 0.85, 5, 10.0, false, 48, 0, 32, 24, true);
        double healAt75Boss = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", coopSt, 0.75, 0.85, 5, 18.0, true, 60, 1, 20, 24, true);
        Check(smithMid > healAt60 && healAt60 < 80.0,
            "T2.2a Co-op HP=0.60: Smith(80) > Heal(" + healAt60.ToString("F1") + ") (no 86.0 hard floor)");
        Check(smithHigh > healAt75Boss && healAt75Boss < 80.0,
            "T2.2b Co-op Act2 BeforeBoss HP=0.75: High-value Smith(88) > Heal(" + healAt75Boss.ToString("F1") + ")");

        // Low HP <= 0.40 still prefers Heal even vs high-value Smith
        double smithTop = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("smith", coopSt, 0.40, 0.85, 5, 25.0, false, 32, 0, 48, 24, true); // 95.0
        double healAt40 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", coopSt, 0.40, 0.85, 5, 25.0, false, 32, 0, 48, 24, true);
        double healAt35 = RestSiteDecisionEvaluator.ScoreRestSiteOptionWithState("heal", coopSt, 0.35, 0.85, 5, 30.0, false, 28, 0, 52, 24, true);
        Check(healAt40 > smithTop && healAt35 > 100.0,
            "T2.2c Co-op HP<=0.40: Heal(" + healAt40.ToString("F1") + ") > Smith(" + smithTop.ToString("F1") + "), HP=0.35 Heal=" + healAt35.ToString("F1"));

        // 2C. LocationSettled queue expiration for RestSiteOptionChosen
        Check(!HybridVirtualPeerPump.ShouldExpireLocationSettledItemPure("RestSiteOptionChosen", 1, 1, 5, 5, 45.0),
            "T2.3a RestSiteOptionChosen does NOT expire after 45s on same RunGen & TotalFloor");
        Check(HybridVirtualPeerPump.ShouldExpireLocationSettledItemPure("RestSiteOptionChosen", 1, 1, 5, 6, 1.0),
            "T2.3b RestSiteOptionChosen expires when TotalFloor changes");
        Check(HybridVirtualPeerPump.ShouldExpireLocationSettledItemPure("RestSiteOptionChosen", 1, 2, 5, 5, 1.0),
            "T2.3c RestSiteOptionChosen expires when RunGen changes");
        Check(HybridVirtualPeerPump.ShouldExpireLocationSettledItemPure("HybridSharedEventVote", 1, 1, 5, 5, 16.0),
            "T2.3d Non-RestSite message still expires after >15s");

        // 2D. Dynamic live option index refresh when mod inserts option before vanilla Heal/Smith
        ArrayList shiftedOpts = new ArrayList();
        shiftedOpts.Add(new HextechAugmentRestSiteOption());
        shiftedOpts.Add(new SmithForgeRestSiteOption());
        shiftedOpts.Add(new HealRestSiteOption());
        shiftedOpts.Add(new SmithRestSiteOption());
        int resolvedSmith = HybridVirtualPeerPump.ResolveLiveRestSiteOptionIndex(shiftedOpts, "smith", 1);
        int resolvedHeal = HybridVirtualPeerPump.ResolveLiveRestSiteOptionIndex(shiftedOpts, "heal", 0);
        Check(resolvedSmith == 3 && resolvedHeal == 2,
            "T2.4 ResolveLiveRestSiteOptionIndex refreshes shifted indices (smith=" + resolvedSmith + ", heal=" + resolvedHeal + ")");

        // 2E. In-flight RestSiteOptionChosen / FromDeckForUpgrade guards against RestSiteSkippedMessage
        ulong bot1 = 90000000000000001UL;
        HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t2-inflight");
        HybridRoomRoster.SetTestHostContextForUnitTests(true);
        NetHostGameService fakeHost = MakeFakeHostSvc();
        HybridRoomRoster.RegisterVirtualBot(bot1, 1, null, fakeHost, false);
        LocalDuoHost.ClearP2PendingChoices("t2-inflight");

        NetPlayerChoiceResult upgRes = PlayerChoiceResult.FromIndex(0).ToNetData();
        LocalDuoHost.EnqueueHybridPrecomputedChoice(bot1, upgRes, "FromDeckForUpgrade", "STRIKE_IRONCLAD", false);
        Check(HybridMultiplayerHostBridge.HasInFlightRestSiteWorkForBot(bot1),
            "T2.5a HasInFlightRestSiteWorkForBot detects pending FromDeckForUpgrade");
        bool skipSent = HybridMultiplayerHostBridge.TryReplyRestSiteSkippedForVirtualBot(fakeHost, bot1, default(RunLocation));
        Check(!skipSent && !HybridVirtualPeerPump.HasQueuedPacketWithTag(bot1, "restsite-skip"),
            "T2.5b TryReplyRestSiteSkippedForVirtualBot does NOT send RestSiteSkippedMessage during in-flight upgrade");
        LocalDuoHost.ClearP2PendingChoices("t2-inflight-done");

        // 2F. _p2PendingChoices FIFO cross-talk elimination by expectedSourceFamily
        Check(LocalDuoHost.ExtractCardSelectSourceFamilyFromStack("at MegaCrit.Sts2.Core.Commands.CardSelectCmd.<FromDeckForUpgrade>d__1.MoveNext()") == "FromDeckForUpgrade",
            "T2.6a ExtractCardSelectSourceFamilyFromStack recognizes async FromDeckForUpgrade frame");
        Check(LocalDuoHost.ExtractCardSelectSourceFamilyFromStack("at MegaCrit.Sts2.Core.Commands.CardSelectCmd.FromDeckForEnchantment()") == "FromDeckForEnchantment",
            "T2.6b ExtractCardSelectSourceFamilyFromStack recognizes FromDeckForEnchantment frame");

        NetPlayerChoiceResult staleGridRes = PlayerChoiceResult.FromIndex(2).ToNetData();
        NetPlayerChoiceResult upgradeRes = PlayerChoiceResult.FromIndex(0).ToNetData();
        int tokStale = LocalDuoHost.EnqueueHybridPrecomputedChoice(bot1, staleGridRes, "FromChooseACardScreen", "hextech_card", false);
        int tokUpg = LocalDuoHost.EnqueueHybridPrecomputedChoice(bot1, upgradeRes, "FromDeckForUpgrade", "BASH", false);
        NetPlayerChoiceResult takenRes;
        int takenTok;
        string takenSrc;
        bool okMatch = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(bot1, false, "FromDeckForUpgrade", out takenRes, out takenTok, out takenSrc);
        Check(okMatch && takenTok == tokUpg && takenSrc == "FromDeckForUpgrade",
            "T2.6c ExpectedSourceFamily='FromDeckForUpgrade' skips stale 'FromChooseACardScreen' and consumes upgrade choice");
        bool okSecond = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(bot1, false, "FromDeckForUpgrade", out takenRes, out takenTok, out takenSrc);
        Check(!okSecond,
            "T2.6d ExpectedSourceFamily='FromDeckForUpgrade' refuses to consume remaining mismatched 'FromChooseACardScreen' entry");
        bool okStaleStillThere = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(bot1, false, "FromChooseACardScreen", out takenRes, out takenTok, out takenSrc);
        Check(okStaleStillThere && takenTok == tokStale,
            "T2.6e Remaining 'FromChooseACardScreen' still consumable by its own family");
        LocalDuoHost.ClearP2PendingChoices("t2-fifo-done");

        Console.WriteLine(string.Format("C# SUMMARY: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests() -> None:
    with tempfile.TemporaryDirectory(prefix="test_pra5_") as tmp:
        tmp_dir = Path(tmp)
        cs_path = tmp_dir / "TestV162PrA5Runner.cs"
        exe_path = tmp_dir / "TestV162PrA5Runner.exe"
        rc_path = tmp_dir / "TestV162PrA5Runner.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll",
            "System.Linq.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{REPO_DLL}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd.append(f"/r:{rp}")
        cmd.append(str(cs_path))

        res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        check(res.returncode == 0, f"Compile C# PR-A5 test harness (rc={res.returncode})")
        if res.returncode != 0:
            print(res.stdout)
            print(res.stderr)
            return

        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [str(STS2_DIR)],
            }
        }), encoding="utf-8")

        run_res = subprocess.run(
            [DOTNET, "exec", str(exe_path), str(REPO_DLL.parent), str(STS2_DIR)],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
        print(run_res.stdout.strip())
        if run_res.stderr.strip():
            print(run_res.stderr.strip())
        check(run_res.returncode == 0, f"Execute C# PR-A5 unit tests (rc={run_res.returncode})")


def run_runner_python_tests() -> None:
    runner_path = REPO / "scripts" / "headless_climb_runner.py"
    spec = importlib.util.spec_from_file_location("headless_climb_runner", str(runner_path))
    mod = importlib.util.module_from_spec(spec)
    assert spec is not None and spec.loader is not None
    spec.loader.exec_module(mod)

    fn = mod._should_restart_exited_worker
    check(fn(0, 3, 3, False, False, False) is False,
          "T3.1 Normal exit (code=0) with completed budget (3/3) does NOT restart worker")
    check(fn(0, 2, 3, True, False, False) is False,
          "T3.2 Normal exit (code=0) with 'Batch complete' does NOT restart worker")
    check(fn(1, 1, 3, False, False, False) is True,
          "T3.3 Crash exit (code=1) restarts worker")
    check(fn(0, 0, 3, False, False, False) is True,
          "T3.4 Premature empty exit (code=0, 0/3, no Batch complete) restarts worker")
    check(fn(0, 1, 1, True, True, True) is True,
          "T3.5 Snapshot-task mode pulls next task when more tasks remain")
    check(fn(0, 1, 1, True, True, False) is False,
          "T3.6 Snapshot-task mode retires worker when no tasks remain")


def run_source_and_binary_guardrails() -> None:
    h_repo = sha256_file(REPO_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    h_game = sha256_file(GAME_DLL)
    check(
        h_repo == h_scratch == h_game,
        f"3x AiTeammate.dll SHA-256 identical ({h_repo[:16]}...)",
    )

    diff_json = subprocess.run(
        ["git", "diff", "--name-only", "--", "mod/*.json"],
        cwd=str(REPO),
        capture_output=True,
        text=True,
    )
    check(
        diff_json.returncode == 0 and diff_json.stdout.strip() == "",
        "Frozen weights mod/*.json zero working-tree diff",
    )

    ld_src = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    check(
        "if (sc <= -9998.0) continue;" in ld_src and "if (isEnchant && chosen == null)" in ld_src,
        "LocalDuoHost NDeckEnchantSelectScreen enforces sc <= -9998.0 guard & refuses force-click",
    )

    fr_src = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    check(
        "[AiTeammate][ModCompat] third-party-enchant asm=" in fr_src,
        "FlowAndRoomPatches logs third-party enchantment diagnostic",
    )


def main() -> int:
    run_source_and_binary_guardrails()
    run_runner_python_tests()
    run_cs_tests()
    print(f"\nTOTAL: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
