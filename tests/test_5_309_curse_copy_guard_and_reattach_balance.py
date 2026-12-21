#!/usr/bin/env python3
"""Directive v1.3 verification suite (#5.309):
Fix A: Hand / Deck card-selection curse guard (fixes 'Create/Copy Ascender's Bane').
Fix B: Decimillipede ReattachPower balanced HP trimming & same-turn full clear.
"""

from __future__ import annotations

import hashlib
import json
import re
import subprocess
import sys
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
MOD_DIR = REPO / "mod"
REPO_DLL = MOD_DIR / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
SCRATCH_DIR = REPO / "scratch" / "bin"
SCRATCH_DLL = SCRATCH_DIR / "AiTeammate.dll"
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
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Runs;

public static class Test5309Runner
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

    static CardModel MakeFakeCard(string entry, CardType cardType)
    {
        CardModel c = new StrikeIronclad();
        SetFieldOrProp(c, "IsMutable", true);
        SetFieldOrProp(c, "Type", cardType);
        ModelId mid = Uninit<ModelId>();
        SetFieldOrProp(mid, "Entry", entry);
        SetFieldOrProp(mid, "Category", "CARD");
        SetFieldOrProp(c, "Id", mid);
        return c;
    }

    static Creature MakeDecimillipedeSegment(string monsterEntry, int hp, int reattachAmount)
    {
        Creature c = Uninit<Creature>();
        SetFieldOrProp(c, "Side", CombatSide.Enemy);
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", Math.Max(hp, 120));
        SetFieldOrProp(c, "_block", 0);

        MonsterModel mm = Uninit<DecimillipedeSegmentFront>();
        ModelId mid = Uninit<ModelId>();
        SetFieldOrProp(mid, "Entry", monsterEntry);
        SetFieldOrProp(mid, "Category", "MONSTER");
        SetFieldOrProp(mm, "Id", mid);
        SetFieldOrProp(c, "Monster", mm);

        PowerModel rp = Uninit<ReattachPower>();
        ModelId pid = Uninit<ModelId>();
        SetFieldOrProp(pid, "Entry", "REATTACH_POWER");
        SetFieldOrProp(pid, "Category", "POWER");
        SetFieldOrProp(rp, "Id", pid);
        SetFieldOrProp(rp, "_amount", reattachAmount);
        SetFieldOrProp(rp, "_owner", c);

        List<PowerModel> powers = new List<PowerModel>();
        powers.Add(rp);
        SetFieldOrProp(c, "_powers", powers);
        return c;
    }

    static CombatState MakeCombatState(List<Creature> enemies)
    {
        CombatState cs = Uninit<CombatState>();
        List<Creature> allies = new List<Creature>();
        SetFieldOrProp(cs, "_allies", allies);
        SetFieldOrProp(cs, "_enemies", enemies);
        SetFieldOrProp(cs, "RoundNumber", 2);
        return cs;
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
        // =====================================================================
        // PART A: Curse copy guard assertions
        // =====================================================================
        Check(LocalDuoHost.DetectHandSelectionPurpose(null) == "add_to_hand",
            "Fix A1: DetectHandSelectionPurpose(null) defaults to add_to_hand");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "copy a card") == "add_to_hand",
            "Fix A1: 'copy' -> add_to_hand");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "duplicate a card in hand") == "add_to_hand",
            "Fix A1: 'duplicate' -> add_to_hand");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "创生一张手牌复制") == "add_to_hand",
            "Fix A1: '创生' -> add_to_hand");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "生成一张卡牌") == "add_to_hand",
            "Fix A1: '生成' -> add_to_hand");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "") == "add_to_hand",
            "Fix A1: empty prompt -> add_to_hand");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "some unrecognized prompt") == "add_to_hand",
            "Fix A1: unknown prompt -> add_to_hand");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "discard a card") == "discard",
            "Fix A1: 'discard' -> discard");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "弃牌 1 张") == "discard",
            "Fix A1: '弃牌' -> discard");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "exhaust a card") == "exhaust",
            "Fix A1: 'exhaust' -> exhaust");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "消耗一张牌") == "exhaust",
            "Fix A1: '消耗' -> exhaust");
        Check(LocalDuoHost.DetectHandSelectionPurposeFromText("", "upgrade a card") == "upgrade",
            "Fix A1: 'upgrade' -> upgrade");

        CardModel curseBane = MakeFakeCard("ASCENDERS_BANE", CardType.Curse);
        CardModel statusBurn = MakeFakeCard("BURN", CardType.Status);
        CardModel strike = MakeFakeCard("STRIKE_IRONCLAD", CardType.Attack);
        CardModel defend = MakeFakeCard("DEFEND_IRONCLAD", CardType.Skill);

        Check(LocalDuoHost.IsCurseOrStatusOrUnplayableCard(curseBane), "Fix A helper: ASCENDERS_BANE flagged as curse/status/unplayable");
        Check(LocalDuoHost.IsCurseOrStatusOrUnplayableCard(statusBurn), "Fix A helper: BURN flagged as curse/status/unplayable");
        Check(!LocalDuoHost.IsCurseOrStatusOrUnplayableCard(strike), "Fix A helper: STRIKE_IRONCLAD is normal playable card");

        List<CardModel> handCurseFirst = new List<CardModel>();
        handCurseFirst.Add(curseBane);
        handCurseFirst.Add(statusBurn);
        handCurseFirst.Add(strike);
        handCurseFirst.Add(defend);

        CardModel suppressedPick = ChoiceSuppressionPatches.SelectBestSuppressedHandCard(null, null, handCurseFirst, "add_to_hand");
        Check(suppressedPick != null && suppressedPick.Id.Entry == "STRIKE_IRONCLAD",
            "Fix A2: SelectBestSuppressedHandCard skips ASCENDERS_BANE & BURN for add_to_hand (picked " + (suppressedPick != null ? suppressedPick.Id.Entry : "null") + ")");

        List<CardModel> onlyCurses = new List<CardModel>();
        onlyCurses.Add(curseBane);
        CardModel suppressedOnlyCurse = ChoiceSuppressionPatches.SelectBestSuppressedHandCard(null, null, onlyCurses, "add_to_hand");
        Check(suppressedOnlyCurse != null && suppressedOnlyCurse.Id.Entry == "ASCENDERS_BANE",
            "Fix A2: SelectBestSuppressedHandCard falls back to index 0 when all candidates are curses");

        CardSelectorPrefs positivePrefs = new CardSelectorPrefs(new LocString("cards", "COPY_CARD_PROMPT"), 1, 1);
        List<CardModel> safeFallback = FlowPatches.InCombatHandSelectPatch.BuildSafeInCombatHandFallback(handCurseFirst, positivePrefs, "FromHand");
        Check(safeFallback.Count == 1 && safeFallback[0].Id.Entry == "STRIKE_IRONCLAD",
            "Fix A3: BuildSafeInCombatHandFallback skips ASCENDERS_BANE for positive/unknown intent");

        List<CardModel> discardFallback = FlowPatches.InCombatHandSelectPatch.BuildSafeInCombatHandFallback(handCurseFirst, positivePrefs, "FromHandForDiscard");
        Check(discardFallback.Count == 1 && discardFallback[0].Id.Entry == "ASCENDERS_BANE",
            "Fix A3: BuildSafeInCombatHandFallback keeps index 0 for explicit FromHandForDiscard");

        int chooseIdx = FlowPatches.InCombatCardSelectPatch.PickSafeChooseACardFallbackIndex(handCurseFirst);
        Check(chooseIdx == 2, "Fix A3: PickSafeChooseACardFallbackIndex skips ASCENDERS_BANE & BURN (idx=" + chooseIdx + ")");
        int chooseOnlyCurseIdx = FlowPatches.InCombatCardSelectPatch.PickSafeChooseACardFallbackIndex(onlyCurses);
        Check(chooseOnlyCurseIdx == 0, "Fix A3: PickSafeChooseACardFallbackIndex falls back to 0 when all curses");

        Check(FlowPatches.CardSelectFromDeckGenericPatch.ResolveGenericDeckSelectIsPositive("create a copy"),
            "Fix A4: DeckGeneric 'create' -> positive");
        Check(FlowPatches.CardSelectFromDeckGenericPatch.ResolveGenericDeckSelectIsPositive("创生复制"),
            "Fix A4: DeckGeneric '创生' -> positive");
        Check(FlowPatches.CardSelectFromDeckGenericPatch.ResolveGenericDeckSelectIsPositive("生成卡牌"),
            "Fix A4: DeckGeneric '生成' -> positive");
        Check(FlowPatches.CardSelectFromDeckGenericPatch.ResolveGenericDeckSelectIsPositive("unknown prompt"),
            "Fix A4: DeckGeneric unknown prompt -> positive (no accidental curse pick)");
        Check(!FlowPatches.CardSelectFromDeckGenericPatch.ResolveGenericDeckSelectIsPositive("remove a card from deck"),
            "Fix A4: DeckGeneric 'remove' -> negative");
        Check(!FlowPatches.CardSelectFromDeckGenericPatch.ResolveGenericDeckSelectIsPositive("移除一张牌"),
            "Fix A4: DeckGeneric '移除' -> negative");
        Check(!FlowPatches.CardSelectFromDeckGenericPatch.ResolveGenericDeckSelectIsPositive("变化一张牌"),
            "Fix A4: DeckGeneric '变化' -> negative");

        // =====================================================================
        // PART B: Three-segment ReattachPower balance & full-clear assertions
        // =====================================================================
        Dictionary<string, LearnedValueStore.PowerSemanticEntry> reg = PowerFullRegistry.Build();
        Check(reg.ContainsKey("ReattachPower") && reg["ReattachPower"].Role == LearnedValueStore.PowerSemanticRole.DeathHook,
            "Fix B1: PowerFullRegistry registers ReattachPower as DeathHook");

        // Assertion 1: Suppress isolated single kill (55 / 120 / 120)
        Creature segA = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_FRONT", 55, 60);
        Creature segB = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_MIDDLE", 120, 60);
        Creature segC = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_BACK", 120, 60);
        List<Creature> enemies1 = new List<Creature>();
        enemies1.Add(segA);
        enemies1.Add(segB);
        enemies1.Add(segC);
        CombatState cs1 = MakeCombatState(enemies1);

        LearnedValueStore.SimCombatOverlay simKillLowest = new LearnedValueStore.SimCombatOverlay();
        simKillLowest.SimExtraDamage[segA] = 60; // isolated kill: 0 / 120 / 120

        LearnedValueStore.SimCombatOverlay simTrimHighest = new LearnedValueStore.SimCombatOverlay();
        simTrimHighest.SimExtraDamage[segB] = 60; // balanced trim: 55 / 60 / 120

        double scoreKillLowest = Act2BossTactics5_200.EvaluateLiveTerminalAdjustment(cs1, null, 55.0, 0, false, simKillLowest);
        double scoreTrimHighest = Act2BossTactics5_200.EvaluateLiveTerminalAdjustment(cs1, null, 60.0, 0, false, simTrimHighest);
        Console.WriteLine("[INFO] Reattach Assertion 1: scoreKillLowest=" + scoreKillLowest.ToString("F2") + " vs scoreTrimHighest=" + scoreTrimHighest.ToString("F2"));
        Check(scoreKillLowest < scoreTrimHighest,
            "Fix B3 Assertion 1: Isolated single kill (" + scoreKillLowest.ToString("F2") + ") < balanced HP trim (" + scoreTrimHighest.ToString("F2") + ")");

        // Assertion 2: Reward same-turn full clear (40 / 40 / 40)
        Creature seg2A = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_FRONT", 40, 60);
        Creature seg2B = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_MIDDLE", 40, 60);
        Creature seg2C = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_BACK", 40, 60);
        List<Creature> enemies2 = new List<Creature>();
        enemies2.Add(seg2A);
        enemies2.Add(seg2B);
        enemies2.Add(seg2C);
        CombatState cs2 = MakeCombatState(enemies2);

        LearnedValueStore.SimCombatOverlay simFullClear = new LearnedValueStore.SimCombatOverlay();
        simFullClear.SimExtraDamage[seg2A] = 40;
        simFullClear.SimExtraDamage[seg2B] = 40;
        simFullClear.SimExtraDamage[seg2C] = 40;

        LearnedValueStore.SimCombatOverlay simLeaveOne = new LearnedValueStore.SimCombatOverlay();
        simLeaveOne.SimExtraDamage[seg2A] = 40;
        simLeaveOne.SimExtraDamage[seg2B] = 40;

        double scoreFullClear = Act2BossTactics5_200.EvaluateLiveTerminalAdjustment(cs2, null, 120.0, 3, true, simFullClear);
        double scoreLeaveOne = Act2BossTactics5_200.EvaluateLiveTerminalAdjustment(cs2, null, 80.0, 0, false, simLeaveOne);
        Console.WriteLine("[INFO] Reattach Assertion 2: scoreFullClear=" + scoreFullClear.ToString("F2") + " vs scoreLeaveOne=" + scoreLeaveOne.ToString("F2"));
        Check(scoreFullClear > scoreLeaveOne + 100.0,
            "Fix B3 Assertion 2: Full clear (" + scoreFullClear.ToString("F2") + ") >> leave one alive (" + scoreLeaveOne.ToString("F2") + ")");

        // Verify PickBestSlyAttackTarget prefers highest effHp when >=2 ReattachPower enemies alive
        MethodInfo mSly = typeof(NativeTacticalRlEngine).GetMethod("PickBestSlyAttackTarget", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Check(mSly != null, "Fix B4: PickBestSlyAttackTarget method found");
        if (mSly != null)
        {
            Creature slyPick = (Creature)mSly.Invoke(null, new object[] { cs1, null });
            Check(slyPick != null && slyPick != segA && slyPick.CurrentHp == 120,
                "Fix B4: PickBestSlyAttackTarget picks 120 HP segment instead of 55 HP segment when >=2 ReattachPower alive");
        }

        // Sprint 2.5 regression: actorFacingFatal == true && highHpSurvivors == true must NOT discount isolated kill penalty
        Creature fatalActorCr = Uninit<Creature>();
        SetFieldOrProp(fatalActorCr, "Side", CombatSide.Player);
        SetFieldOrProp(fatalActorCr, "_currentHp", 10);
        SetFieldOrProp(fatalActorCr, "_maxHp", 80);
        SetFieldOrProp(fatalActorCr, "_block", 0);
        SetFieldOrProp(fatalActorCr, "_powers", new List<PowerModel>());
        Player fatalActor = Uninit<Player>();
        SetFieldOrProp(fatalActor, "Creature", fatalActorCr);
        SetFieldOrProp(fatalActor, "NetId", (ulong)1);

        Creature fSegA = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_FRONT", 55, 60);
        Creature fSegB = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_MIDDLE", 120, 60);
        Creature fSegC = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_BACK", 120, 60);
        var fatalAi = new SingleAttackIntent(25);
        var fatalMv = new MoveState("TEST_FATAL", null, new AbstractIntent[] { fatalAi });
        SetFieldOrProp(fSegB.Monster, "NextMove", fatalMv);
        SetFieldOrProp(fSegB.Monster, "_creature", fSegB);
        List<Creature> fEnemies = new List<Creature>();
        fEnemies.Add(fSegA);
        fEnemies.Add(fSegB);
        fEnemies.Add(fSegC);
        CombatState fCs = MakeCombatState(fEnemies);
        List<Creature> fAllies = new List<Creature>();
        fAllies.Add(fatalActorCr);
        RunState fRs = Uninit<RunState>();
        List<Player> fPlayers = new List<Player>();
        fPlayers.Add(fatalActor);
        SetFieldOrProp(fRs, "_players", fPlayers);
        SetFieldOrProp(fRs, "<Modifiers>k__BackingField", new List<ModifierModel>());
        SetFieldOrProp(fRs, "<BadgeModels>k__BackingField", new List<BadgeModel>());
        SetFieldOrProp(fRs, "<RunModels>k__BackingField", new List<RunModel>());
        SetFieldOrProp(fRs, "_allCards", new List<CardModel>());
        SetFieldOrProp(fatalActor, "_runState", fRs);

        SetFieldOrProp(fCs, "_allies", fAllies);
        SetFieldOrProp(fCs, "<RunState>k__BackingField", fRs);
        SetFieldOrProp(fCs, "<Modifiers>k__BackingField", new List<ModifierModel>());
        SetFieldOrProp(fCs, "<BadgeModels>k__BackingField", new List<BadgeModel>());
        SetFieldOrProp(fCs, "<RunModels>k__BackingField", new List<RunModel>());
        SetFieldOrProp(fCs, "_allCards", new List<CardModel>());
        SetFieldOrProp(fSegA, "<CombatState>k__BackingField", fCs);
        SetFieldOrProp(fSegB, "<CombatState>k__BackingField", fCs);
        SetFieldOrProp(fSegC, "<CombatState>k__BackingField", fCs);
        SetFieldOrProp(fatalActorCr, "<CombatState>k__BackingField", fCs);

        LearnedValueStore.SimCombatOverlay simKillFatal = new LearnedValueStore.SimCombatOverlay();
        simKillFatal.SimExtraDamage[fSegA] = 60;
        double incFatal = LearnedValueStore.EstimateUnblockedIncoming(fCs, fatalActor);
        double scoreKillFatal = Act2BossTactics5_200.EvaluateLiveTerminalAdjustment(fCs, fatalActor, 55.0, 1, false, simKillFatal);
        Console.WriteLine("[INFO] Sprint2.5 fatal regression: inc=" + incFatal.ToString("F1") + " actorHp=10 scoreKillFatal=" + scoreKillFatal.ToString("F2"));
        Check(incFatal >= 10.0 && scoreKillFatal <= -250.0,
            "Sprint 2.5: actorFacingFatal=true && highHpSurvivors=true keeps full isolated kill penalty (inc=" + incFatal.ToString("F1") + ", adj=" + scoreKillFatal.ToString("F2") + ")");

        // Sprint 2.5: P1 ScoreCardPlayAdjustment hard block on killing non-last segment when others > 35% MaxHP
        Creature p1SegA = MakeDecimillipedeSegment("DECIMILLIPEDE_SEGMENT_FRONT", 5, 60);
        List<Creature> p1Enemies = new List<Creature>();
        p1Enemies.Add(p1SegA);
        p1Enemies.Add(fSegB);
        p1Enemies.Add(fSegC);
        CombatState p1Cs = MakeCombatState(p1Enemies);
        SetFieldOrProp(p1Cs, "_allies", fAllies);
        SetFieldOrProp(p1Cs, "<RunState>k__BackingField", fRs);
        SetFieldOrProp(p1Cs, "<Modifiers>k__BackingField", new List<ModifierModel>());
        SetFieldOrProp(p1Cs, "<BadgeModels>k__BackingField", new List<BadgeModel>());
        SetFieldOrProp(p1Cs, "<RunModels>k__BackingField", new List<RunModel>());
        SetFieldOrProp(p1Cs, "_allCards", new List<CardModel>());
        CardModel strikeP1 = new StrikeIronclad();
        SetFieldOrProp(strikeP1, "IsMutable", true);
        SetFieldOrProp(strikeP1, "Type", CardType.Attack);
        ModelId sidP1 = Uninit<ModelId>();
        SetFieldOrProp(sidP1, "Entry", "STRIKE_IRONCLAD");
        SetFieldOrProp(sidP1, "Category", "CARD");
        SetFieldOrProp(strikeP1, "Id", sidP1);
        double p1CardAdj = Act2BossTactics5_200.ScoreCardPlayAdjustment(p1Cs, fatalActor, strikeP1, p1SegA);
        Console.WriteLine("[INFO] Sprint2.5 P1 single-card guard: p1CardAdj=" + p1CardAdj.ToString("F2"));
        Check(p1CardAdj <= -200.0,
            "Sprint 2.5: P1 ScoreCardPlayAdjustment blocks isolated kill when other segments >35% HP (adj=" + p1CardAdj.ToString("F2") + ")");

        Console.WriteLine("[C# SUMMARY] pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    # 1. Three-DLL SHA-256 parity
    for p in (REPO_DLL, SCRATCH_DLL, GAME_DLL):
        check(p.exists(), f"DLL exists: {p}")
    if REPO_DLL.exists() and SCRATCH_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_scratch == h_game, f"3-DLL SHA-256 parity ({h_repo[:16]}...)")

    # 2. Static checks for all patched sites
    btr_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8-sig")
    p2_src = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8-sig")
    flow_src = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8-sig")
    mod_src = (REPO / "src" / "AiTeammateMod.cs").read_text(encoding="utf-8-sig")
    duo_src = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8-sig")

    check("IsCurseOrStatusOrUnplayableCard" in duo_src, "Static Fix A: IsCurseOrStatusOrUnplayableCard defined in LocalDuoHost.cs")
    check("SelectBestSuppressedHandCard" in mod_src, "Static Fix A: PlayerHandSelectCardsPrefix wired to SelectBestSuppressedHandCard")
    check("PickSafeChooseACardFallbackIndex" in flow_src, "Static Fix A: FromChooseACardScreenPrefix wired to PickSafeChooseACardFallbackIndex")
    check("ResolveGenericDeckSelectIsPositive" in flow_src, "Static Fix A: CardSelectFromDeckGenericPatch wired to ResolveGenericDeckSelectIsPositive")

    check("targetHasReattach && aliveReattachCount >= 2" in btr_src,
          "Static Fix B2: ScoreCombatCardPlay clears fake lethal flags on isolated ReattachPower kill")
    check("!(aliveReattachCount >= 2 && singleTargetAttack && !aoeHitsLowest)" in btr_src,
          "Static Fix B2: ScoreCombatCardPlay suppresses +24 single-target lowest-HP focus on >=2 ReattachPower")
    check("EvaluateLiveTerminalAdjustment(cs, actor, simDamage, killCount, boardCleared, node.Sim)" in p2_src,
          "Static Fix B4: P2DecisionEngine passes node.Sim to EvaluateLiveTerminalAdjustment")
    check("EvaluatePowerDeathImpact(cs, e, sim, out bdkLast, out sebLast, out edsLast)" in p2_src,
          "Static Fix B4: EvaluateLastStandBeamScore consults EvaluatePowerDeathImpact before killCount++")
    check("aliveReattachSerp >= 2" in p2_src,
          "Static Fix B4: SERPENT_FORM_POWER targets highest effHp ReattachPower segment when >=2 alive")

    # 3. Compile & run C# offline verification harness
    cs_path = SCRATCH_DIR / "Test5309Runner.cs"
    exe_path = SCRATCH_DIR / "Test5309Runner.exe"
    rc_path = SCRATCH_DIR / "Test5309Runner.runtimeconfig.json"

    try:
        cs_path.write_text(CS_RUNNER, encoding="utf-8")
        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
            "System.IO.dll", "System.IO.FileSystem.dll",
            "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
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

        comp = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if comp.stdout:
            print(comp.stdout)
        if comp.stderr:
            print(comp.stderr)
        check(comp.returncode == 0, f"C# Test5309Runner compiled cleanly (rc={comp.returncode})")

        if comp.returncode == 0:
            rc_path.write_text(json.dumps({
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
                }
            }), encoding="utf-8")
            proc = subprocess.run(
                [DOTNET, "exec", str(exe_path)],
                capture_output=True, text=True, encoding="utf-8", errors="replace",
            )
            if proc.stdout:
                print(proc.stdout)
            if proc.stderr:
                print(proc.stderr)
            check(proc.returncode == 0, f"C# Test5309Runner passed all runtime assertions (rc={proc.returncode})")
    finally:
        for tmp in SCRATCH_DIR.glob("Test5309*"):
            try:
                tmp.unlink()
            except OSError:
                pass

    print(f"\n[test_5_309_curse_copy_guard_and_reattach_balance] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
