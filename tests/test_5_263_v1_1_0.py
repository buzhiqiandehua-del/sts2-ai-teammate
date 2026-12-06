#!/usr/bin/env python3
"""Directive #5.263 (AiTeammate v1.1.0) verification suite:
1. HumanFirstTurnGate: WaitForP1 pauses P2/P3/P4; F7/EndTurn/P1Dead/Headless releases all; F9 HoldKill
   never releases; round/combatGen change resets; Sync Vuln-undo requires playable Attack card & caps at 2.
2. CombatCardBlacklistAndWatchdog: expanded fingerprint prevents false blacklist on 0-cost draw/power/stars;
   2x no-progress or dispatch exceptions blacklist per-bot without cross-bot overwrite; 8.0s stall
   watchdog respects WaitForP1 and P1 choice/drag states.
3. ModCompatModalAndVoteGuard: strict high-risk node + CN/EN keyword blacklist; AutoAdvanceUnknownModModal=false
   default never blind-clicks unknown modals (HUD notice only); Channel A handles mock 3rd-party
   RollbackVoteRequestMessage across bots, ignores vanilla/high-risk messages, logs diagnostics once,
   and catches exceptions cleanly.
4. AlphaDefect feature sanitization & P2DecisionEngine emergency target resolution + Reload purge.
5. Manifest version == "1.1.0" and default settings waitForHumanFirst=false, autoAdvanceUnknownModModal=false.
"""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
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


MOCK_MOD_CS = r"""
using System;

namespace MockThirdPartyRollbackMod
{
    public sealed class RollbackVoteRequestMessage
    {
        public int RoundNumber;
        public ulong SenderId;
        public bool Agree;
        public string Token;
    }

    public sealed class RollbackVoteResponseMessage
    {
        public int RoundNumber;
        public ulong SenderId;
        public bool Agree;
        public string Token;
    }

    public sealed class DisconnectKickMessage
    {
        public ulong SenderId;
        public bool Agree;
    }

    public sealed class MalformedModMessage
    {
        public bool VoteAgree { get { throw new InvalidOperationException("boom"); } }
    }
}
"""

CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using AiTeammate.AlphaDefect;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;

public static class Test5263Runner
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
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll();
    }

    private sealed class DummyCard : CardModel
    {
        public DummyCard(TargetType tt) : base(0, CardType.Attack, CardRarity.Common, tt)
        {
        }
    }

    private static Creature MakeCreature(bool alive, int hp)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        var fCur = typeof(Creature).GetField("_currentHp", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (fCur != null) fCur.SetValue(c, alive ? hp : 0);
        var fMax = typeof(Creature).GetField("_maxHp", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (fMax != null) fMax.SetValue(c, hp);
        return c;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // ================================================================
        // 1. HumanFirstTurnGate (WaitForP1 3-state zero-deadlock gate)
        // ================================================================
        HumanFirstTurnGate.ResetAll("unit-start");
        HumanFirstTurnGate.WaitForHumanFirstEnabled = true;

        var g1 = HumanFirstTurnGate.Evaluate(true, false, true, true, 1, 10, true, false);
        Check(g1 == HumanFirstTurnGate.GateState.WaitingForP1 && HumanFirstTurnGate.IsWaitingForP1,
            "WaitForP1 pauses bots at round 1 start");

        // F9 (HoldKill) MUST NOT release WaitForP1
        TurnCoordinator.HoldKillEnabled = true;
        var gHoldKill = HumanFirstTurnGate.Evaluate(true, false, true, true, 1, 10, true, false);
        Check(gHoldKill == HumanFirstTurnGate.GateState.WaitingForP1,
            "HoldKill (F9) does NOT release WaitForP1 gate");
        TurnCoordinator.HoldKillEnabled = false;

        // F7 releases ALL bots for round 1
        bool changed = HumanFirstTurnGate.ReleaseForCurrentRound(1, 10, "hotkey-F7");
        var g2 = HumanFirstTurnGate.Evaluate(true, false, true, true, 1, 10, true, false);
        Check(changed && g2 == HumanFirstTurnGate.GateState.ReleasedForRound && !HumanFirstTurnGate.IsWaitingForP1,
            "F7 releases shared round latch for all bots");

        // Round 2 automatically re-arms WaitingForP1
        var g3 = HumanFirstTurnGate.Evaluate(true, false, true, true, 2, 10, true, false);
        Check(g3 == HumanFirstTurnGate.GateState.WaitingForP1,
            "New round (1 -> 2) resets latch to WaitingForP1");

        // P1 clicking EndTurn releases round 2, and subsequent P1 UndoEndTurn stays released
        var g4 = HumanFirstTurnGate.Evaluate(true, false, true, true, 2, 10, true, true);
        var g4Undo = HumanFirstTurnGate.Evaluate(true, false, true, true, 2, 10, true, false);
        Check(g4 == HumanFirstTurnGate.GateState.ReleasedForRound && g4Undo == HumanFirstTurnGate.GateState.ReleasedForRound,
            "P1 EndTurn releases round 2 and UndoEndTurn preserves ReleasedForRound");

        // Fast-SL combatGen bump re-arms WaitingForP1 on same round
        var gSl = HumanFirstTurnGate.Evaluate(true, false, true, true, 2, 11, true, false);
        Check(gSl == HumanFirstTurnGate.GateState.WaitingForP1,
            "Fast-SL combatGen bump (10 -> 11) re-arms WaitingForP1");

        // P1 dead auto-releases
        var gDead = HumanFirstTurnGate.Evaluate(true, false, true, true, 2, 11, false, false);
        Check(gDead == HumanFirstTurnGate.GateState.ReleasedForRound,
            "P1 dead automatically releases WaitForP1 gate");

        // Headless / AutoP1 strictly bypasses WaitForP1
        var gHeadless = HumanFirstTurnGate.Evaluate(true, true, true, true, 3, 11, true, false);
        Check(gHeadless == HumanFirstTurnGate.GateState.Idle,
            "Headless/AutoP1 strictly bypasses WaitForP1 (state=Idle)");

        // Sync-mode Vuln undo debounce: requires Attack card & max 2 undos
        bool undoBlockOnly = LocalDuoHost.ShouldBotUndoEndTurnV110(
            true, true, 0, 1, 1, 3, 3, 0, 0, true, false, 2, 0, false, false, false);
        bool undoWithAtk = LocalDuoHost.ShouldBotUndoEndTurnV110(
            true, true, 0, 1, 1, 3, 3, 0, 0, true, false, 2, 0, true, false, false);
        bool undoCapHit = LocalDuoHost.ShouldBotUndoEndTurnV110(
            true, true, 2, 1, 1, 3, 3, 0, 0, true, false, 2, 0, true, false, false);
        bool undoP1Reopen = LocalDuoHost.ShouldBotUndoEndTurnV110(
            true, true, 0, 1, 1, 3, 3, 0, 0, true, false, 0, 0, false, true, false);
        Check(!undoBlockOnly && undoWithAtk && !undoCapHit && undoP1Reopen,
            "Sync Vuln-undo requires Attack card, enforces cap=2, and supports P1 UndoEndTurn");

        // ================================================================
        // 2. CombatCardBlacklistAndWatchdog (Expanded fingerprint + 8s stall)
        // ================================================================
        CombatCardBlacklistAndWatchdog.ResetAll("unit-start");
        object cardA = new object();
        object cardB = new object();
        object cardC = new object();

        var fp0 = new CombatBotStateFingerprint
        {
            HandCount = 3,
            HandInstanceHash = CombatBotStateFingerprint.ComputeHandInstanceHash(new object[] { cardA, cardB, cardC }),
            DiscardCount = 2,
            ExhaustCount = 0,
            Energy = 3,
            Stars = 0,
            BotPowerCount = 0,
            BotPowerStackSum = 0,
            EnemyHpSum = 40,
            BotBlock = 0
        };
        // 0-cost draw changes HandInstanceHash + DiscardCount even if HandCount/Energy/EnemyHp/Block stay same!
        var fpAfterDraw = fp0;
        fpAfterDraw.HandInstanceHash = CombatBotStateFingerprint.ComputeHandInstanceHash(new object[] { cardA, cardC, cardB });
        fpAfterDraw.DiscardCount = 3;

        object newlyBlk;
        int failCnt;
        CombatCardBlacklistAndWatchdog.RecordDispatchAttempt(2UL, cardA, 1, 1, fp0);
        bool blk0 = CombatCardBlacklistAndWatchdog.ObserveBeforeNextDecision(2UL, 1, 1, true, fpAfterDraw, out newlyBlk, out failCnt);
        Check(!blk0 && CombatCardBlacklistAndWatchdog.GetCardFailCount(2UL, cardA, 1, 1) == 0,
            "Expanded fingerprint detects 0-cost draw/pile change and prevents false blacklisting");

        // 2x zero-progress attempts blacklist cardA for Bot 2 only
        CombatCardBlacklistAndWatchdog.RecordDispatchAttempt(2UL, cardA, 1, 1, fp0);
        bool blk1 = CombatCardBlacklistAndWatchdog.ObserveBeforeNextDecision(2UL, 1, 1, true, fp0, out newlyBlk, out failCnt);
        Check(!blk1 && !CombatCardBlacklistAndWatchdog.IsCardBlacklisted(2UL, cardA, 1, 1),
            "1st no-progress attempt does NOT blacklist yet");
        CombatCardBlacklistAndWatchdog.RecordDispatchAttempt(2UL, cardA, 1, 1, fp0);
        bool blk2 = CombatCardBlacklistAndWatchdog.ObserveBeforeNextDecision(2UL, 1, 1, true, fp0, out newlyBlk, out failCnt);
        Check(blk2 && object.ReferenceEquals(newlyBlacklistedOrNull(newlyBlk), cardA)
            && CombatCardBlacklistAndWatchdog.IsCardBlacklisted(2UL, cardA, 1, 1)
            && !CombatCardBlacklistAndWatchdog.IsCardBlacklisted(3UL, cardA, 1, 1),
            "2nd no-progress attempt blacklists cardA for Bot 2 only (Bot 3 unaffected)");

        // 2x exceptions on Bot 3 cardB blacklists cardB cleanly
        CombatCardBlacklistAndWatchdog.RecordDispatchException(3UL, cardB, 1, 1);
        CombatCardBlacklistAndWatchdog.RecordDispatchException(3UL, cardB, 1, 1);
        Check(CombatCardBlacklistAndWatchdog.IsCardBlacklisted(3UL, cardB, 1, 1)
            && !CombatCardBlacklistAndWatchdog.IsCardBlacklisted(2UL, cardB, 1, 1),
            "Per-bot exception blacklist isolates Bot 2 and Bot 3");

        // 8.0s Turn Stall Watchdog
        double stalled;
        bool s0 = CombatCardBlacklistAndWatchdog.ShouldForceEndTurnOnStall(2UL, 1, 1, false, true, true, false, true, fp0, 100.0, out stalled);
        bool s79 = CombatCardBlacklistAndWatchdog.ShouldForceEndTurnOnStall(2UL, 1, 1, false, true, true, false, true, fp0, 107.9, out stalled);
        bool sWait = CombatCardBlacklistAndWatchdog.ShouldForceEndTurnOnStall(2UL, 1, 1, true, true, true, false, true, fp0, 130.0, out stalled);
        bool sDrag = CombatCardBlacklistAndWatchdog.ShouldForceEndTurnOnStall(2UL, 1, 1, false, true, true, true, true, fp0, 130.0, out stalled);
        Check(!s0 && !s79 && !sWait && !sDrag,
            "8s watchdog does not fire at 7.9s, nor during WaitForP1, nor while P1 is choosing/dragging");

        CombatCardBlacklistAndWatchdog.ShouldForceEndTurnOnStall(2UL, 1, 1, false, true, true, false, true, fp0, 200.0, out stalled);
        bool s81 = CombatCardBlacklistAndWatchdog.ShouldForceEndTurnOnStall(2UL, 1, 1, false, true, true, false, true, fp0, 208.1, out stalled);
        Check(s81 && stalled >= 8.0,
            "8s watchdog triggers force EndTurn cleanly after 8.1s stall (" + stalled.ToString("F1") + "s)");

        // ================================================================
        // 3. ModCompatModalAndVoteGuard (Blacklist + Default No-Click + Net Vote)
        // ================================================================
        ModCompatModalAndVoteGuard.ResetDiagnosticsForTests();
        Check(ModCompatModalAndVoteGuard.IsNodeTypeBlacklisted("NPauseMenu")
            && ModCompatModalAndVoteGuard.IsNodeTypeBlacklisted("NSettingsScreen")
            && ModCompatModalAndVoteGuard.IsNodeTypeBlacklisted("NAbandonRunConfirmPopup")
            && !ModCompatModalAndVoteGuard.IsNodeTypeBlacklisted("NHextechAugmentPopup"),
            "High-risk vanilla node type blacklist blocks Pause/Settings/Abandon, allows unknown mod popup");

        Check(ModCompatModalAndVoteGuard.IsButtonBlacklisted("ContinueBtn", "暂停", "")
            && ModCompatModalAndVoteGuard.IsButtonBlacklisted("Btn", "设置", "")
            && ModCompatModalAndVoteGuard.IsButtonBlacklisted("Btn", "放弃", "")
            && ModCompatModalAndVoteGuard.IsButtonBlacklisted("Btn", "保存并退出", "")
            && ModCompatModalAndVoteGuard.IsButtonBlacklisted("Btn", "Quit Game", "")
            && ModCompatModalAndVoteGuard.IsButtonBlacklisted("BackButton", "", "")
            && ModCompatModalAndVoteGuard.IsButtonBlacklisted("Btn", "No", "")
            && !ModCompatModalAndVoteGuard.IsButtonBlacklisted("Opt1", "Hextech Overload", "Gain Normal Card"),
            "CN/EN keyword blacklist blocks dangerous buttons while allowing safe Normal/Hextech options");

        // Default AutoAdvanceUnknownModModal=false NEVER clicks even at +10s
        bool shouldClick;
        string notice;
        ModCompatModalAndVoteGuard.EvaluateModalTick(9001UL, "NHextechAugmentPopup", true, false, 10.0, out shouldClick, out notice);
        bool defClick = ModCompatModalAndVoteGuard.EvaluateModalTick(9001UL, "NHextechAugmentPopup", true, false, 20.0, out shouldClick, out notice);
        Check(!defClick && !shouldClick && !string.IsNullOrEmpty(ModCompatModalAndVoteGuard.ManualTakeoverNoticeText),
            "Default AutoAdvanceUnknownModModal=false never blind-clicks and sets HUD manual-takeover notice");
        // Closing modal clears notice
        ModCompatModalAndVoteGuard.EvaluateModalTick(0UL, "", false, false, 21.0, out shouldClick, out notice);
        Check(string.IsNullOrEmpty(ModCompatModalAndVoteGuard.ManualTakeoverNoticeText),
            "Closing modal automatically clears HUD notice");

        // Opt-in auto-advance clicks up to 3 times then fuses, NEVER clicks NPauseMenu
        ModCompatModalAndVoteGuard.EvaluateModalTick(777UL, "NPauseMenu", true, true, 50.0, out shouldClick, out notice);
        bool pauseClick = ModCompatModalAndVoteGuard.EvaluateModalTick(777UL, "NPauseMenu", true, true, 60.0, out shouldClick, out notice);
        Check(!pauseClick && !shouldClick, "NPauseMenu strictly immune even when auto-advance opted in");

        // Channel A: mock third-party RollbackVoteRequestMessage
        Assembly mockAsm = Assembly.LoadFrom(@"F:\dev\AiTeammate\scratch\bin\MockThirdPartyRollbackMod.dll");
        Assembly stsAsm = typeof(CombatState).Assembly;
        Type reqT = mockAsm.GetType("MockThirdPartyRollbackMod.RollbackVoteRequestMessage");
        object reqMsg = Activator.CreateInstance(reqT);
        reqT.GetField("RoundNumber").SetValue(reqMsg, 4);
        reqT.GetField("SenderId").SetValue(reqMsg, 1UL);
        reqT.GetField("Agree").SetValue(reqMsg, false);
        reqT.GetField("Token").SetValue(reqMsg, "sl_4");

        var sentReplies = new List<KeyValuePair<ulong, object>>();
        string d1, d2, dDedup;
        bool rBot2 = ModCompatModalAndVoteGuard.TryAutoRespondModVoteMessage(
            2UL, reqMsg, stsAsm,
            delegate(ulong bId, object rep) { sentReplies.Add(new KeyValuePair<ulong, object>(bId, rep)); },
            100.0, out d1);
        bool rBot3 = ModCompatModalAndVoteGuard.TryAutoRespondModVoteMessage(
            3UL, reqMsg, stsAsm,
            delegate(ulong bId, object rep) { sentReplies.Add(new KeyValuePair<ulong, object>(bId, rep)); },
            100.0, out d2);
        bool rDedup = ModCompatModalAndVoteGuard.TryAutoRespondModVoteMessage(
            2UL, reqMsg, stsAsm,
            delegate(ulong bId, object rep) { sentReplies.Add(new KeyValuePair<ulong, object>(bId, rep)); },
            100.5, out dDedup);

        bool repliesValid = rBot2 && rBot3 && !rDedup && sentReplies.Count == 2;
        if (repliesValid)
        {
            var rep0 = sentReplies[0].Value;
            var rep1 = sentReplies[1].Value;
            repliesValid = rep0.GetType().Name == "RollbackVoteResponseMessage"
                && (bool)rep0.GetType().GetField("Agree").GetValue(rep0)
                && (ulong)rep0.GetType().GetField("SenderId").GetValue(rep0) == 2UL
                && (int)rep0.GetType().GetField("RoundNumber").GetValue(rep0) == 4
                && (ulong)rep1.GetType().GetField("SenderId").GetValue(rep1) == 3UL;
        }
        Check(repliesValid && !string.IsNullOrEmpty(d1) && d2 == null,
            "Channel A responds for Bot 2 & Bot 3 with Agree=true, dedups 3s replies, and logs diag once");

        // High-risk DisconnectKickMessage & malformed throwing message & vanilla sts2.dll assembly ignored safely
        object kickMsg = Activator.CreateInstance(mockAsm.GetType("MockThirdPartyRollbackMod.DisconnectKickMessage"));
        object malMsg = Activator.CreateInstance(mockAsm.GetType("MockThirdPartyRollbackMod.MalformedModMessage"));
        string dkDiag, malDiag, vanDiag;
        bool rKick = ModCompatModalAndVoteGuard.TryAutoRespondModVoteMessage(2UL, kickMsg, stsAsm, null, 200.0, out dkDiag);
        bool rMal = ModCompatModalAndVoteGuard.TryAutoRespondModVoteMessage(2UL, malMsg, stsAsm, null, 200.0, out malDiag);
        object vanMsg = FormatterServices.GetUninitializedObject(stsAsm.GetType("MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.HeartbeatRequestMessage") ?? typeof(CombatState));
        bool rVan = ModCompatModalAndVoteGuard.TryAutoRespondModVoteMessage(2UL, vanMsg, stsAsm, null, 200.0, out vanDiag);
        Check(!rKick && !rMal && !rVan && sentReplies.Count == 2,
            "Channel A ignores DisconnectKick, catches MalformedModMessage without crash, and skips vanilla assembly");

        // ================================================================
        // 4. AlphaDefect safety + Emergency target differentiation + Reload purge
        // ================================================================
        Check(AlphaDefectVocab.UnknownId == 1 && AlphaDefectVocab.PadId == 0
            && !AlphaDefectSessionManager.IsSupportedCharacterKey("CUSTOM_MOD_HERO"),
            "Unknown mod hero falls back cleanly and AlphaDefect UNK=1 invariant preserved");
        Check(AlphaDefectMacroObs.SanitizeFeature(float.NaN, 0f, 100f) == 0f
            && AlphaDefectMacroObs.SanitizeFeature(float.PositiveInfinity, 0f, 100f) == 0f
            && AlphaDefectMacroObs.SanitizeFeature(-5f, 0f, 15f) == 0f
            && AlphaDefectMacroObs.SanitizeFeature(999999f, 0f, 9999f) == 9999f,
            "AlphaDefectMacroObs.SanitizeFeature neutralizes NaN/Inf and clamps out-of-range values");

        var csDummy = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        var actorP = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var allyP = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        Creature actorC = MakeCreature(true, 50);
        Creature allyC = MakeCreature(true, 40);
        Creature enemyC = MakeCreature(true, 30);
        var fPCrea = typeof(Player).GetField("<Creature>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? typeof(Player).GetField("_creature", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        fPCrea.SetValue(actorP, actorC);
        fPCrea.SetValue(allyP, allyC);
        var fCrPlayer = typeof(Creature).GetField("<Player>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? typeof(Creature).GetField("_player", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (fCrPlayer != null)
        {
            fCrPlayer.SetValue(actorC, actorP);
            fCrPlayer.SetValue(allyC, allyP);
        }
        var fCsAllies = typeof(CombatState).GetField("_allies", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (fCsAllies != null) fCsAllies.SetValue(csDummy, new List<Creature> { actorC, allyC });
        var fCsEnemies = typeof(CombatState).GetField("_enemies", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (fCsEnemies != null) fCsEnemies.SetValue(csDummy, new List<Creature> { enemyC });

        bool okE, okA, okS;
        int idxE, idxA, idxS;
        Creature tgtE = NativeTacticalRlEngine.ResolveEmergencyFallbackTarget(csDummy, actorP, new DummyCard(TargetType.AnyEnemy), out okE, out idxE);
        Creature tgtA = NativeTacticalRlEngine.ResolveEmergencyFallbackTarget(csDummy, actorP, new DummyCard(TargetType.AnyAlly), out okA, out idxA);
        Creature tgtS = NativeTacticalRlEngine.ResolveEmergencyFallbackTarget(csDummy, actorP, new DummyCard(TargetType.Self), out okS, out idxS);
        Check(okE && object.ReferenceEquals(tgtE, enemyC)
            && okA && object.ReferenceEquals(tgtA, allyC)
            && okS && tgtS == null,
            "Emergency fallback target resolution distinguishes AnyEnemy, AnyAlly, and Self");

        // ReloadGenerationWatchdog5_262 resets all 3 new modules
        ReloadGenerationWatchdog5_262.ResetForTests();
        HumanFirstTurnGate.Evaluate(true, false, true, true, 1, 1, true, false);
        CombatCardBlacklistAndWatchdog.RecordDispatchException(2UL, cardC, 1, 1);
        ModCompatModalAndVoteGuard.EvaluateModalTick(555UL, "NSomeUnknownMod", true, false, 10.0, out shouldClick, out notice);
        ModCompatModalAndVoteGuard.EvaluateModalTick(555UL, "NSomeUnknownMod", true, false, 20.0, out shouldClick, out notice);
        ReloadGenerationWatchdog5_262.PurgeAllTransientStates("unit-sl-purge", null, true, true, true);
        Check(!HumanFirstTurnGate.IsWaitingForP1
            && !CombatCardBlacklistAndWatchdog.IsCardBlacklisted(2UL, cardC, 1, 1)
            && string.IsNullOrEmpty(ModCompatModalAndVoteGuard.ManualTakeoverNoticeText),
            "ReloadGenerationWatchdog5_262.PurgeAllTransientStates cleanly resets all 3 new v1.1.0 modules");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }

    private static object newlyBlacklistedOrNull(object o) { return o; }
}
"""


def main() -> int:
    manifest = json.loads((REPO / "mod" / "AiTeammate.json").read_text(encoding="utf-8"))
    deployed_manifest = json.loads((MOD_DIR / "AiTeammate.json").read_text(encoding="utf-8"))
    check(manifest.get("version") == "1.1.0" and deployed_manifest.get("version") == "1.1.0",
          f"Manifest version bumped to 1.1.0 (repo={manifest.get('version')}, deployed={deployed_manifest.get('version')})")

    settings = json.loads((REPO / "mod" / "aiteammate_settings.json").read_text(encoding="utf-8"))
    deployed_settings = json.loads((MOD_DIR / "aiteammate_settings.json").read_text(encoding="utf-8"))
    check(settings.get("waitForHumanFirst") is False and settings.get("autoAdvanceUnknownModModal") is False
          and deployed_settings.get("waitForHumanFirst") is False and deployed_settings.get("autoAdvanceUnknownModModal") is False,
          "Default settings persist waitForHumanFirst=false and autoAdvanceUnknownModModal=false cleanly")

    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    mock_cs = scratch_bin / "MockThirdPartyRollbackMod.cs"
    mock_dll = scratch_bin / "MockThirdPartyRollbackMod.dll"
    cs_path = scratch_bin / "Test5263Runner.cs"
    exe_path = scratch_bin / "Test5263Runner.exe"
    rc_path = scratch_bin / "Test5263Runner.runtimeconfig.json"

    mock_cs.write_text(MOCK_MOD_CS, encoding="utf-8")
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    base_refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.ComponentModel.Primitives.dll", "System.Console.dll",
            "System.Diagnostics.Process.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]

    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:library", f"/out:{mock_dll}"] + base_refs + [str(mock_cs)],
        check=True,
    )

    refs = base_refs + [f"/r:{MOD_DIR / 'AiTeammate.dll'}"]
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    proc = subprocess.run([DOTNET, "exec", str(exe_path)], check=False)
    for tmp in (mock_cs, mock_dll, cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0, f"C# Test5263Runner exited rc={proc.returncode}")

    print(f"\n[test_5_263_v1_1_0] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
