#!/usr/bin/env python3
"""Directive #5.303 verification suite:
1. Case 1 (Task 1.1): Concurrent precomputed choice queues (FromCombatPile + FromChooseACardScreen)
   - Different result types & canonical families do not cancel each other
   - FIFO type-strict dequeue (CombatCard vs Index) with ZERO cross-type fallback
   - Same-family double-Prefix deduplication preserved (test_5_290 compatible)
   - WaitForRemoteChoicePrefix checks CardSelectCmd.FromCombatPile and passes preferCombatCardChoice
2. Case 2 (Task 1.2 & 1.3): 3P/4P InCombatHandDecide + cross-player P1->Bot potion choice recovery
   - InCombatHandDecide uses LocalSquadManager5_209.IsAiBot
   - IsCrossPlayerTriggeredByP1 detects P1->Bot HookPlayerChoiceContext without polluting ActivePotionResolvedCard
   - SignalPlayerChoiceEndedGuardPatch aligns LocalContext.NetId only in LocalDuoHost (NEVER hybrid/observer)
   - OverlayStackPushPrefix covers multi-bot queues
3. Case 3 (Task 2): Multi-bot (P2/P3/P4) UsePotionAction continuation tracking
   - ActionExecutionWindowExitPatch covers P3/P4 managed bots via IsAiBotNetId
   - TurnCoordinator tracks & resolves _activePotionContinuationOwnerNetId via ResolveContinuationBotPlayer
4. Case 4 (Task 3): Necrobinder 4 exclusive potions + Osty summon + non-lethal Doom beam scoring
   - BONE_BREW / POTION_OF_DOOM / POWDERED_DEMISE / POT_OF_GHOULS classified & allowed in Elite/Boss
   - Normal-room conservation preserved (PotionRoomPolicy5_190 & PotionTactics)
   - ApplyOstySummonSim wakes dead Osty and adds HP; ComputeNonLethalDoomTerminalValue scores Boss >= Elite > Normal and skips lethal DoT
5. Red lines:
   - Strict C# 5 syntax in all 8 touched .cs files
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
    REPO / "src" / "FlowAndRoomPatches.cs",
    REPO / "src" / "LocalDuoHost.cs",
    REPO / "src" / "AiTeammateMod.cs",
    REPO / "src" / "TurnCoordinator.cs",
    REPO / "src" / "PotionRoomPolicy5_190.cs",
    REPO / "src" / "BattleTraceRecorder.cs",
    REPO / "src" / "PotionFullRegistry.cs",
    REPO / "src" / "P2DecisionEngine.cs",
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


def slice_between(src: str, start_marker: str, end_marker: str, fallback_len: int = 9000) -> str:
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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using AiTeammate;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;

public static class Test5303Runner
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
        Type mm = typeof(NetPlayerChoiceResult).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManager");
        Type mms = typeof(NetPlayerChoiceResult).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManagerState");
        FieldInfo fState = mm != null ? mm.GetField("<State>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fState != null && mms != null) fState.SetValue(null, Enum.Parse(mms, "Initialized"));

        Type rh = typeof(NetPlayerChoiceResult).Assembly.GetType("MegaCrit.Sts2.Core.Helpers.ReflectionHelper");
        FieldInfo fModTypes = rh != null ? rh.GetField("_modTypes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fModTypes != null && fModTypes.GetValue(null) == null) fModTypes.SetValue(null, new Type[0]);

        Type ai = typeof(NetPlayerChoiceResult).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo");
        if (ai != null)
        {
            MethodInfo mAiInit = ai.GetMethod("Init", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (mAiInit != null) mAiInit.Invoke(null, null);
        }
        MessageTypes.Initialize();
        ActionTypes.Initialize();
        ModelDb.Init();
    }

    static int CountPendingForBot(ulong botNetId)
    {
        FieldInfo f = typeof(LocalDuoHost).GetField("_p2PendingChoices", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (f == null) return -1;
        IList list = f.GetValue(null) as IList;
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
    static bool CallHybridCardSelectBridgeTryPassThrough(
        Player player,
        Func<NetPlayerChoiceResult> buildNetResult,
        string source,
        string summary)
    {
        Type bridgeType = typeof(FlowPatches).GetNestedType("HybridCardSelectBridge", BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo m = bridgeType != null ? bridgeType.GetMethod("TryPassThrough", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
        if (m == null) throw new MissingMethodException("FlowPatches.HybridCardSelectBridge", "TryPassThrough");
        return (bool)m.Invoke(null, new object[] { player, buildNetResult, source, summary });
    }

    static int RunAll()
    {
        InitOfflineSubsystems();

        // ---------------- Case 1: Concurrent CombatCard + Index precomputed queues ----------------
        HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5303-start");
        LocalDuoHost.ClearP2PendingChoices("t-5303-start");
        try
        {
            HybridRoomRoster.SetTestHostContextForUnitTests(true);
            ulong botId = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            ENetHost fakeTransport = Uninit<ENetHost>();
            SetFieldOrProp(fakeTransport, "_isConnected", true);
            NetHostGameService fakeHost = Uninit<NetHostGameService>();
            SetFieldOrProp(fakeHost, "_netHost", fakeTransport);
            CharacterModel ch = null;
            foreach (CharacterModel c in ModelDb.AllCharacters) { ch = c; break; }
            HybridRoomRoster.RegisterVirtualBot(botId, 1, ch, fakeHost, false);

            Player botPlayer = Uninit<Player>();
            SetFieldOrProp(botPlayer, "<NetId>k__BackingField", botId);

            NetPlayerChoiceResult combatRes = new NetPlayerChoiceResult();
            combatRes.type = PlayerChoiceType.CombatCard;
            NetPlayerChoiceResult indexRes = PlayerChoiceResult.FromIndex((int?)2).ToNetData();

            bool q1 = CallHybridCardSelectBridgeTryPassThrough(
                botPlayer, delegate() { return combatRes; }, "FromCombatPile", "Dredge-card");
            bool q2 = CallHybridCardSelectBridgeTryPassThrough(
                botPlayer, delegate() { return indexRes; }, "FromChooseACardScreen", "SkillPotion-pick");
            Check(q1 && q2, "Case 1: TryPassThrough queued both FromCombatPile (CombatCard) and FromChooseACardScreen (Index)");
            Check(CountPendingForBot(botId) == 2,
                "Case 1: Concurrent CombatCard + Index choices remain distinct in FIFO queue (count=" + CountPendingForBot(botId) + ")");

            // Index requester must skip leading CombatCard and dequeue Index cleanly!
            NetPlayerChoiceResult outRes;
            int outTok;
            string outSrc;
            bool tookIdx = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(botId, false, out outRes, out outTok, out outSrc);
            Check(tookIdx && outRes.type == PlayerChoiceType.Index && outSrc == "FromChooseACardScreen",
                "Case 1: preferCombatCard=false skips leading CombatCard and consumes matching Index (src=" + outSrc + ")");

            // Asking for another Index must NOT fall back to the remaining CombatCard!
            NetPlayerChoiceResult missingRes;
            int missingTok;
            string missingSrc;
            bool crossFallback = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(botId, false, out missingRes, out missingTok, out missingSrc);
            Check(!crossFallback,
                "Case 1: preferCombatCard=false strictly refuses to consume remaining CombatCard (zero cross-type fallback)");

            // Now CombatCard requester gets its CombatCard!
            NetPlayerChoiceResult outCombat;
            int outCombatTok;
            string outCombatSrc;
            bool tookCombat = LocalDuoHost.TryTakeHybridPrecomputedChoiceForTests(botId, true, out outCombat, out outCombatTok, out outCombatSrc);
            Check(tookCombat && outCombat.type == PlayerChoiceType.CombatCard && outCombatSrc == "FromCombatPile",
                "Case 1: preferCombatCard=true consumes FromCombatPile CombatCard entry (src=" + outCombatSrc + ")");
            Check(CountPendingForBot(botId) == 0, "Case 1: All concurrent entries cleanly drained");

            // Regression check for #5.290: same family double-Prefix STILL replaces old entry (count == 1)
            bool d1 = CallHybridCardSelectBridgeTryPassThrough(
                botPlayer, delegate() { return combatRes; }, "CardSelectFromHandBotPatch", "prefix1");
            bool d2 = CallHybridCardSelectBridgeTryPassThrough(
                botPlayer, delegate() { return combatRes; }, "FromHand", "prefix2");
            Check(d1 && d2 && CountPendingForBot(botId) == 1,
                "Case 1: Same-family double-Prefix deduplication still keeps count == 1 (test_5_290 compatibility)");

            // ---------------- Case 2: Cross-player detection (while hybrid bot is registered) ----------------
            bool prevP1Exec = TurnCoordinator.IsP1ActionExecuting;
            try
            {
                TurnCoordinator.IsP1ActionExecuting = true;
                Check(FlowPatches.CardSelectFromChooseACardScreenPatch.IsCrossPlayerTriggeredByP1(null, botPlayer),
                    "Case 2: IsCrossPlayerTriggeredByP1 returns true when P1 action is executing for Bot choice");
                TurnCoordinator.IsP1ActionExecuting = false;
                Check(!FlowPatches.CardSelectFromChooseACardScreenPatch.IsCrossPlayerTriggeredByP1(null, botPlayer),
                    "Case 2: IsCrossPlayerTriggeredByP1 returns false when P1 is not executing and context is null");
            }
            finally
            {
                TurnCoordinator.IsP1ActionExecuting = prevP1Exec;
            }

            if (TurnCoordinator.GetPlayer1NetId() == 1UL)
            {
                Player p1Owner = Uninit<Player>();
                SetFieldOrProp(p1Owner, "<NetId>k__BackingField", 1UL);
                HookPlayerChoiceContext p1HookCtx = Uninit<HookPlayerChoiceContext>();
                SetFieldOrProp(p1HookCtx, "<Owner>k__BackingField", p1Owner);
                Player p2Owner = Uninit<Player>();
                SetFieldOrProp(p2Owner, "<NetId>k__BackingField", botId);
                HookPlayerChoiceContext p2HookCtx = Uninit<HookPlayerChoiceContext>();
                SetFieldOrProp(p2HookCtx, "<Owner>k__BackingField", p2Owner);
                Check(FlowPatches.CardSelectFromChooseACardScreenPatch.IsCrossPlayerTriggeredByP1(p1HookCtx, botPlayer),
                    "Case 2: IsCrossPlayerTriggeredByP1 detects P1-owned HookPlayerChoiceContext targeting Bot");
                Check(!FlowPatches.CardSelectFromChooseACardScreenPatch.IsCrossPlayerTriggeredByP1(p2HookCtx, botPlayer),
                    "Case 2: IsCrossPlayerTriggeredByP1 returns false when HookPlayerChoiceContext belongs to same Bot");
            }
        }
        finally
        {
            LocalDuoHost.ClearP2PendingChoices("t-5303-end");
            HybridMultiplayerHostBridge.ResetForCleanRunOrMenu("t-5303-end");
            HybridRoomRoster.SetTestHostContextForUnitTests(false);
        }

        // ---------------- Case 2b: SignalPlayerChoiceEndedGuardPatch ----------------

        Check(SignalPlayerChoiceEndedGuardPatch.ShouldAlignP1NetIdForSignalChoiceEnded(1UL, 1UL, true, false, false, 2UL),
            "Case 2: SignalPlayerChoiceEndedGuardPatch aligns P1 NetId in LocalDuoHost when LocalContext != P1");
        Check(!SignalPlayerChoiceEndedGuardPatch.ShouldAlignP1NetIdForSignalChoiceEnded(1UL, 1UL, true, true, false, 2UL),
            "Case 2: SignalPlayerChoiceEndedGuardPatch NEVER touches LocalContext in Hybrid multiplayer");
        Check(!SignalPlayerChoiceEndedGuardPatch.ShouldAlignP1NetIdForSignalChoiceEnded(1UL, 1UL, true, false, true, 2UL),
            "Case 2: SignalPlayerChoiceEndedGuardPatch NEVER runs in ObserverOnly mode");
        Check(!SignalPlayerChoiceEndedGuardPatch.ShouldAlignP1NetIdForSignalChoiceEnded(1UL, 1UL, true, false, false, 1UL),
            "Case 2: SignalPlayerChoiceEndedGuardPatch skips no-op swap when already P1");

        // ---------------- Case 3: Multi-bot continuation resolver safety ----------------
        Check(TurnCoordinator.ResolveContinuationBotPlayer(0UL) == null,
            "Case 3: ResolveContinuationBotPlayer returns null cleanly outside an active run");

        // ---------------- Case 4: Necrobinder 4 potions + Osty summon + non-lethal Doom ----------------
        PotionModel boneBrew = null;
        PotionModel potionOfDoom = null;
        PotionModel powderedDemise = null;
        PotionModel potOfGhouls = null;
        foreach (PotionModel pm in ModelDb.AllPotions)
        {
            if (pm == null || pm.Id == null) continue;
            string eid = (pm.Id.Entry ?? "").ToUpperInvariant();
            if (eid == "BONE_BREW") boneBrew = pm;
            else if (eid == "POTION_OF_DOOM") potionOfDoom = pm;
            else if (eid == "POWDERED_DEMISE") powderedDemise = pm;
            else if (eid == "POT_OF_GHOULS") potOfGhouls = pm;
        }
        Check(boneBrew != null && potionOfDoom != null && powderedDemise != null && potOfGhouls != null,
            "Case 4: Located all 4 Necrobinder potions in sts2.dll ModelDb.AllPotions");

        if (boneBrew != null && potionOfDoom != null && powderedDemise != null && potOfGhouls != null)
        {
            PotionSemanticInfo iBone = PotionClassifier.Classify(boneBrew);
            PotionSemanticInfo iDoom = PotionClassifier.Classify(potionOfDoom);
            PotionSemanticInfo iPow = PotionClassifier.Classify(powderedDemise);
            PotionSemanticInfo iGhouls = PotionClassifier.Classify(potOfGhouls);
            Check(iBone.Summon == 15, "Case 4: BONE_BREW classified with Summon == 15 (actual=" + iBone.Summon + ")");
            Check(iDoom.Doom == 33, "Case 4: POTION_OF_DOOM classified with Doom == 33 (actual=" + iDoom.Doom + ")");
            Check(iPow.Doom == 9, "Case 4: POWDERED_DEMISE classified with Doom == 9 (actual=" + iPow.Doom + ")");
            Check(iGhouls.RandomCards == 2 && iGhouls.DrawCards == 2,
                "Case 4: POT_OF_GHOULS classified with RandomCards==2 && DrawCards==2");
        }

        // Elite gate allows PotionAllowsEliteSetup, Normal room without setup/lethal stays Denied (zero regression!)
        PotionGateInput5_190 eliteSetupGate = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Elite,
            ActorHp = 60,
            ActorMaxHp = 70,
            EnemyTotalEffectiveHp = 90,
            TotalIncoming = 0.0,
            PotionAllowsEliteSetup = true,
        };
        PotionNormalReason5_190 eliteDec = PotionRoomPolicy5_190.Evaluate(eliteSetupGate);
        Check(eliteDec == PotionNormalReason5_190.BeltFullValue,
            "Case 4: PotionRoomPolicy5_190 allows Elite setup Necrobinder potions when PotionAllowsEliteSetup=true (reason=" + eliteDec + ")");

        PotionGateInput5_190 normalConserveGate = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Normal,
            ActorHp = 60,
            ActorMaxHp = 70,
            EnemyTotalEffectiveHp = 40,
            TotalIncoming = 0.0,
            EmptyPotionSlots = 1,
            PotionDamage = 33,
            PotionKillsAllRemaining = false,
            PotionAllowsEliteSetup = false,
        };
        PotionNormalReason5_190 normalDec = PotionRoomPolicy5_190.Evaluate(normalConserveGate);
        Check(normalDec == PotionNormalReason5_190.Denied,
            "Case 4: PotionRoomPolicy5_190 preserves Normal-room potion conservation for non-lethal setup");

        // PotionTactics.EvaluateCombat: POWDERED_DEMISE in Boss turn 3 accepted; low-threat Normal conserved
        PotionDecision decBossDemise = PotionTactics.EvaluateCombat(new PotionContext
        {
            PotionId = "POWDERED_DEMISE",
            IsBossOrElite = true,
            Turn = 3,
            EnemyHp = 95,
            EmptyPotionSlots = 1,
        });
        Check(!decBossDemise.Veto && decBossDemise.Score > 0.0,
            "Case 4: POWDERED_DEMISE positively scored on mid-fight Boss/Elite turn (score=" + decBossDemise.Score.ToString("F1") + ")");

        PotionDecision decNormDemise = PotionTactics.EvaluateCombat(new PotionContext
        {
            PotionId = "POWDERED_DEMISE",
            IsBossOrElite = false,
            Turn = 2,
            EnemyHp = 30,
            EmptyPotionSlots = 1,
        });
        Check(!decNormDemise.ShouldDrink && decNormDemise.Score < 0.0,
            "Case 4: POWDERED_DEMISE penalized/conserved in low-threat Normal room (score=" + decNormDemise.Score.ToString("F1") + ")");

        // Osty summon simulation from dead Osty
        LearnedValueStore.SimCombatOverlay ostySim = new LearnedValueStore.SimCombatOverlay();
        ostySim.SimOstyAlive = false;
        ostySim.SimOstyHp = 0;
        ostySim.SimOstyMaxHp = 0;
        NativeTacticalRlEngine.ApplyOstySummonSim(ostySim, 15);
        Check(ostySim.SimOstyAlive && ostySim.SimOstyHp == 15 && ostySim.SimOstyMaxHp == 15,
            "Case 4: ApplyOstySummonSim revives dead Osty and grants +15 HP/MaxHP for BONE_BREW");

        // ComputeNonLethalDoomTerminalValue
        CombatState fakeCs = Uninit<CombatState>();
        List<Creature> enemies = new List<Creature>();
        Creature bossEnemy = Uninit<Creature>();
        SetFieldOrProp(bossEnemy, "_currentHp", 100);
        SetFieldOrProp(bossEnemy, "_powers", new List<PowerModel>());
        enemies.Add(bossEnemy);
        SetFieldOrProp(fakeCs, "_enemies", enemies);

        LearnedValueStore.SimCombatOverlay doomSim = new LearnedValueStore.SimCombatOverlay();
        doomSim.SimDoomAdded[bossEnemy] = 20;
        double vBoss = NativeTacticalRlEngine.ComputeNonLethalDoomTerminalValue(fakeCs, doomSim, true, false);
        double vElite = NativeTacticalRlEngine.ComputeNonLethalDoomTerminalValue(fakeCs, doomSim, false, true);
        double vNorm = NativeTacticalRlEngine.ComputeNonLethalDoomTerminalValue(fakeCs, doomSim, false, false);
        Check(vBoss > vElite && vElite > vNorm && vNorm > 0.0,
            "Case 4: ComputeNonLethalDoomTerminalValue strictly ordered Boss(" + vBoss.ToString("F1")
            + ") > Elite(" + vElite.ToString("F1") + ") > Normal(" + vNorm.ToString("F1") + ") > 0");

        // Lethal Doom must return 0.0 from ComputeNonLethalDoomTerminalValue (avoid double-counting DoT kill)
        Creature lethalEnemy = Uninit<Creature>();
        SetFieldOrProp(lethalEnemy, "_currentHp", 20);
        SetFieldOrProp(lethalEnemy, "_powers", new List<PowerModel>());
        enemies[0] = lethalEnemy;
        LearnedValueStore.SimCombatOverlay lethalSim = new LearnedValueStore.SimCombatOverlay();
        lethalSim.SimDoomAdded[lethalEnemy] = 20;
        double vLethal = NativeTacticalRlEngine.ComputeNonLethalDoomTerminalValue(fakeCs, lethalSim, true, false);
        Check(Math.Abs(vLethal) < 1e-6,
            "Case 4: ComputeNonLethalDoomTerminalValue skips lethal Doom (v=" + vLethal + ")");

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

    flow_src = sources["FlowAndRoomPatches.cs"]
    duo_src = sources["LocalDuoHost.cs"]
    mod_src = sources["AiTeammateMod.cs"]
    tc_src = sources["TurnCoordinator.cs"]

    # ---------- Case 1 static contracts ----------
    wrc = slice_between(duo_src, "public static bool WaitForRemoteChoicePrefix(", "public static bool WaitForRemoteChoicePostfix(", 6000)
    check('"CardSelectCmd.FromCombatPile"' in wrc,
          "Case 1: WaitForRemoteChoicePrefix recognizes CardSelectCmd.FromCombatPile")
    check("TryTakeP2PendingChoice(out pending, player.NetId, preferCombatCardChoice)" in wrc
          and "preferCombatCardChoice || inCombatChoice" not in wrc,
          "Case 1: WaitForRemoteChoicePrefix passes strict preferCombatCardChoice (no || inCombatChoice)")

    ttp = slice_between(duo_src, "private static bool TryTakeP2PendingChoice(out P2PendingChoice choice, ulong ownerNetId, bool preferCombatCard)", "private static FieldInfo _cardRewardCardsField", 5000)
    check("fallbackIndex" not in ttp and "candidateIsCombatCard == preferCombatCard" in ttp,
          "Case 1: TryTakeP2PendingChoice enforces strict CombatCard vs Index FIFO matching with zero cross-type fallback")

    # ---------- Case 2 static contracts ----------
    ihd = slice_between(flow_src, "public static List<CardModel> InCombatHandDecide(", "private static bool TrySelectDredge", 2500)
    check("LocalSquadManager5_209.IsAiBot(player)" in ihd,
          "Case 2: InCombatHandDecide generalized to 3P/4P via LocalSquadManager5_209.IsAiBot(player)")

    choose_src = slice_between(flow_src, "public static class CardSelectFromChooseACardScreenPatch", "public static class CardSelectFromDeckForEnchantmentPatch", 10000)
    check("triggeredByP1 || TurnCoordinator.IsInCombat()" in choose_src
          and "if (!triggeredByP1)" in choose_src
          and "TurnCoordinator.ActivePotionResolvedCard = text;" in choose_src
          and "owner=P2" not in choose_src,
          "Case 2: CardSelectFromChooseACardScreenPatch isolates P1->Bot potion choice and logs dynamic owner")

    check("GameActionPlayerChoiceContext" in mod_src and "HookPlayerChoiceContext" in mod_src
          and "SignalPlayerChoiceEndedGuardPatch" in mod_src,
          "Case 2: AiTeammateMod hooks SignalPlayerChoiceEnded on both GameAction and Hook choice contexts")

    osp = slice_between(mod_src, "public static class OverlayStackPushPatch", "public static class ", 6000)
    if not osp:
        osp = slice_between(mod_src, "OverlayStackPushPrefix(", "OverlayStackPushPostfix(", 6000)
    check("LocalSquadManager5_209.IsAiBot" in osp and "LocalSquadManager5_209.IsAiBotNetId" in osp,
          "Case 2: OverlayStackPushPrefix generalizes bot owner & paused queue check across P2/P3/P4")

    # ---------- Case 3 static contracts ----------
    axp = slice_between(mod_src, "public static class ActionExecutionWindowExitPatch", "public static class ", 4000)
    check("LocalSquadManager5_209.IsAiBotNetId(action.OwnerId)" in axp,
          "Case 3: ActionExecutionWindowExitPatch handles UsePotionAction for P3/P4 managed bots")

    hpc = slice_between(tc_src, "public static void HandlePotionActionCompleted(", "private static void ExecuteP2PotionContinuation()", 9000)
    check("ResolveContinuationBotPlayer(action.OwnerId)" in hpc
          and "_activePotionContinuationOwnerNetId" in hpc,
          "Case 3: TurnCoordinator tracks and resolves actual continuation bot owner across P2/P3/P4")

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
    cs_path = bin_dir / "Test5303Runner.cs"
    exe_path = bin_dir / "Test5303Runner.exe"
    rc_path = bin_dir / "Test5303Runner.runtimeconfig.json"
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
    check(comp.returncode == 0, f"C# Test5303Runner compiled cleanly (rc={comp.returncode})")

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
        check(proc.returncode == 0, f"C# Test5303Runner passed all runtime assertions (rc={proc.returncode})")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_303_concurrent_choice_and_necro_potions] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
