#!/usr/bin/env python3
"""Directive #5.276 verification suite:
1. Static source-contract checks:
   - CombatNnueEvaluator5_193.cs untouched in git diff; CombatCrossAttnReranker5_226.cs feature
     extraction/scaling formulas untouched (only baseInc switched to actor-scoped damage +
     ShouldBlockPureOverblockOverride post-check in RerankTopK).
   - ComputeEnemyAttackIntentDamageForActor wraps LocalContext.NetId in try/finally and never
     mutates LocalContext when ObserverMode.IsObserverOnlyActive() is true.
   - DecideLiveDetailedCore, EvaluateTerminalBeamScore, DoesBeamNodeSurvive, ScoreCombatCardPlay,
     EvaluateCandidateResidual, ComputeDefenseSupportMetric, CoopPhaseScheduler5_232, LocalDuoHost
     all wire the 3 modules cleanly without C# 6+ syntax.
   - Protected files/assets untouched; dual-side AiTeammate.dll SHA-256 identical.
2. Offline C# Runtime Unit Tests (Test5276Runner):
   - Case 1 (Weak -> 12 dmg -> exact 13 block + Strike, NOT 18 block 0 dmg):
     Enemy base 16 atk -> Hunter (P3) prioritized by CoopPhaseScheduler5_232 ("team_setup_weak_first")
     applies Weak -> enemy becomes 12 atk; Warrior (P2) 3 energy with Defend(5), Shrug(8), Strike(6), Defend(5)
     picks Shrug + Defend + Strike (13 block + 6 dmg), never Shrug + Defend + Defend (18 block, 0 dmg).
   - Case 2 (Weak -> 8 dmg -> 2 energy exact 8 block + Strike):
     Enemy base 11 -> floor(11 * 0.75) = 8; Warrior 2 energy with Defend(5), Shrug(8), Strike(6)
     picks Shrug + Strike (8 block + 6 dmg), never Shrug + Defend.
   - Case 3 (P1 Vulnerable does NOT contaminate P2 incoming damage snapshot):
     P1 has VulnerablePower (1.5x -> 18) while P2 has none (12), LocalContext.NetId stuck at P1 (1).
     ComputeEnemyAttackIntentDamageForActor(..., p2, ...) returns 12.0 (not 18.0) and strictly restores
     LocalContext.NetId = 1 afterwards!
   - Case 4 (Block retention/conversion synergy exemption):
     Barricade, Blur, Calipers, BodySlam, Juggernaut each return HasBlockRetentionOrConversionSynergy == true,
     ComputePureOverblockPenalty == 0.0, and ShouldBlockPureOverblockOverride == false.
     Without synergy, ShouldBlockPureOverblockOverride blocks pure-overblock override while preserving damage/utility upgrades.
   - Case 5 (p1-opener-first skips pure vanilla Defend when teammate has playable Weak, allows Draw/Power/Debuff):
     LocalDuoHost.IsAllowedOpenerInterleaveCard(DefendIronclad, true) == false, while
     ShrugItOff (draw), Neutralize (debuff), Barricade (Power) return true!
"""

from __future__ import annotations

import hashlib
import json
import re
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_DLL = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core\AiTeammate.dll")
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
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


def slice_between(src: str, start_marker: str, end_marker: str) -> str:
    s = src.find(start_marker)
    if s < 0:
        return ""
    e = src.find(end_marker, s)
    return src[s:e] if e > s else src[s:]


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
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

internal static class Test5276Entry
{
    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        Type runner = typeof(Test5276Entry).Assembly.GetType("Test5276Runner");
        MethodInfo runMi = runner.GetMethod("RunAll", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (int)runMi.Invoke(null, null);
    }
}

internal static class Test5276Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Assert(bool cond, string msg)
    {
        if (cond)
        {
            _pass++;
            Console.WriteLine("[C# PASS] " + msg);
        }
        else
        {
            _fail++;
            Console.WriteLine("[C# FAIL] " + msg);
        }
    }

    private static void SetFieldOrProp(object obj, string name, object val)
    {
        if (obj == null) return;
        Type t = obj.GetType();
        while (t != null)
        {
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    private static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        SetFieldOrProp(c, "_powers", new List<PowerModel>());
        SetFieldOrProp(c, "<Side>k__BackingField", side);
        SetFieldOrProp(c, "_side", side);
        return c;
    }

    private static T MakePower<T>(int amount, Creature owner) where T : PowerModel
    {
        var pw = (T)Activator.CreateInstance(typeof(T), true);
        SetFieldOrProp(pw, "<Id>k__BackingField", new ModelId("POWER", typeof(T).Name.ToUpperInvariant()));
        SetFieldOrProp(pw, "<IsMutable>k__BackingField", true);
        SetFieldOrProp(pw, "_amount", amount);
        SetFieldOrProp(pw, "<Amount>k__BackingField", amount);
        SetFieldOrProp(pw, "_owner", owner);
        SetFieldOrProp(pw, "<Owner>k__BackingField", owner);
        return pw;
    }

    private static void AddPower(Creature c, PowerModel pw)
    {
        var list = c.Powers as IList<PowerModel>;
        if (list == null) { list = new List<PowerModel>(); SetFieldOrProp(c, "_powers", list); }
        list.Add(pw);
    }

    private static RelicModel MakeRelic(string entryName)
    {
        Type relType = null;
        foreach (Type t in typeof(CardModel).Assembly.GetTypes())
        {
            if (t.IsSubclassOf(typeof(RelicModel)) && !t.IsAbstract)
            {
                relType = t;
                break;
            }
        }
        var r = (RelicModel)FormatterServices.GetUninitializedObject(relType);
        SetFieldOrProp(r, "<Id>k__BackingField", new ModelId("RELIC", entryName));
        SetFieldOrProp(r, "<IsMutable>k__BackingField", true);
        return r;
    }

    private static CardModel MakeRealCard(Type cardType, string entry, CardType ct, TargetType tt, int cost, int dmg, int blk, int draw, int weak, Player owner)
    {
        var card = (CardModel)FormatterServices.GetUninitializedObject(cardType);
        SetFieldOrProp(card, "<Id>k__BackingField", new ModelId("CARD", entry));
        SetFieldOrProp(card, "<IsMutable>k__BackingField", true);
        SetFieldOrProp(card, "<Type>k__BackingField", ct);
        SetFieldOrProp(card, "_type", ct);
        SetFieldOrProp(card, "<TargetType>k__BackingField", tt);
        SetFieldOrProp(card, "_targetType", tt);
        SetFieldOrProp(card, "<Owner>k__BackingField", owner);
        SetFieldOrProp(card, "_owner", owner);
        SetFieldOrProp(card, "_exhaustOnPlay", false);

        var dvList = new List<DynamicVar>();
        if (dmg > 0) dvList.Add(new DamageVar(dmg, ValueProp.Move));
        if (blk > 0) dvList.Add(new BlockVar(blk, ValueProp.Move));
        if (draw > 0) dvList.Add(new DynamicVar("Cards", draw));
        if (weak > 0) dvList.Add(new DynamicVar("WeakPower", weak));
        var dyn = new DynamicVarSet(dvList.ToArray());
        SetFieldOrProp(card, "_dynamicVars", dyn);
        SetFieldOrProp(card, "<DynamicVars>k__BackingField", dyn);

        var energyCost = new CardEnergyCost(card, cost, false);
        SetFieldOrProp(card, "_energyCost", energyCost);
        SetFieldOrProp(card, "<EnergyCost>k__BackingField", energyCost);
        return card;
    }

    private static Player MakePlayer(ulong netId, int energy, List<CardModel> handCards)
    {
        var c = MakeCreature(60, 70, 0, CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        SetFieldOrProp(p, "<IsActiveForHooks>k__BackingField", true);
        var deck = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(deck, "_cards", new List<CardModel>());
        SetFieldOrProp(deck, "<Cards>k__BackingField", new List<CardModel>());
        SetFieldOrProp(p, "<Deck>k__BackingField", deck);
        SetFieldOrProp(p, "_runPiles", new CardPile[] { deck });
        SetFieldOrProp(p, "_relics", new List<RelicModel>());
        SetFieldOrProp(p, "_potionSlots", new List<PotionModel>());
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "_player", p);
        SetFieldOrProp(pcs, "_pets", new List<Creature>());
        SetFieldOrProp(pcs, "_energy", energy);
        SetFieldOrProp(pcs, "<Energy>k__BackingField", energy);
        var hand = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(hand, "_cards", handCards ?? new List<CardModel>());
        SetFieldOrProp(hand, "<Cards>k__BackingField", handCards ?? new List<CardModel>());
        var draw = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(draw, "_cards", new List<CardModel>());
        SetFieldOrProp(draw, "<Cards>k__BackingField", new List<CardModel>());
        var disc = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(disc, "_cards", new List<CardModel>());
        SetFieldOrProp(disc, "<Cards>k__BackingField", new List<CardModel>());
        var exh = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(exh, "_cards", new List<CardModel>());
        SetFieldOrProp(exh, "<Cards>k__BackingField", new List<CardModel>());
        var playP = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(playP, "_cards", new List<CardModel>());
        SetFieldOrProp(playP, "<Cards>k__BackingField", new List<CardModel>());
        SetFieldOrProp(pcs, "<Hand>k__BackingField", hand);
        SetFieldOrProp(pcs, "_hand", hand);
        SetFieldOrProp(pcs, "<DrawPile>k__BackingField", draw);
        SetFieldOrProp(pcs, "_drawPile", draw);
        SetFieldOrProp(pcs, "<DiscardPile>k__BackingField", disc);
        SetFieldOrProp(pcs, "<ExhaustPile>k__BackingField", exh);
        SetFieldOrProp(pcs, "<PlayPile>k__BackingField", playP);
        SetFieldOrProp(pcs, "<OrbQueue>k__BackingField", new MegaCrit.Sts2.Core.Entities.Orbs.OrbQueue(p));
        SetFieldOrProp(pcs, "_piles", new CardPile[] { hand, draw, disc, exh, playP });
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
        return p;
    }

    private static Creature MakeAttackingEnemy(int hp, int attackDmg, CombatState csToAttach)
    {
        var enemy = MakeCreature(hp, hp, 0, CombatSide.Enemy);
        Type monsterBase = typeof(MonsterModel);
        Type concreteMonster = null;
        foreach (Type t in monsterBase.Assembly.GetTypes())
        {
            if (t.IsSubclassOf(monsterBase) && !t.IsAbstract)
            {
                concreteMonster = t;
                break;
            }
        }
        var m = (MonsterModel)FormatterServices.GetUninitializedObject(concreteMonster);
        var ai = new SingleAttackIntent(attackDmg);
        var mv = new MoveState("TEST_ATK", null, new AbstractIntent[] { ai });
        SetFieldOrProp(m, "<NextMove>k__BackingField", mv);
        SetFieldOrProp(m, "_nextMove", mv);
        SetFieldOrProp(m, "_creature", enemy);
        SetFieldOrProp(enemy, "<Monster>k__BackingField", m);
        SetFieldOrProp(enemy, "_monster", m);
        if (csToAttach != null) SetFieldOrProp(enemy, "<CombatState>k__BackingField", csToAttach);
        return enemy;
    }

    private static CombatState MakeCombatState(List<Player> players, List<Creature> enemies, bool attachCsToCreatures)
    {
        var rs = (RunState)FormatterServices.GetUninitializedObject(typeof(RunState));
        SetFieldOrProp(rs, "_players", players);
        SetFieldOrProp(rs, "<Modifiers>k__BackingField", new List<ModifierModel>());
        SetFieldOrProp(rs, "<BadgeModels>k__BackingField", new List<BadgeModel>());
        SetFieldOrProp(rs, "<RunModels>k__BackingField", new List<RunModel>());
        SetFieldOrProp(rs, "_allCards", new List<CardModel>());

        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        SetFieldOrProp(cs, "<RunState>k__BackingField", rs);
        SetFieldOrProp(cs, "<Modifiers>k__BackingField", new List<ModifierModel>());
        SetFieldOrProp(cs, "<BadgeModels>k__BackingField", new List<BadgeModel>());
        SetFieldOrProp(cs, "<RunModels>k__BackingField", new List<RunModel>());
        SetFieldOrProp(cs, "_allCards", new List<CardModel>());
        var allies = new List<Creature>();
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i] != null && players[i].Creature != null)
            {
                allies.Add(players[i].Creature);
                SetFieldOrProp(players[i], "_runState", rs);
                if (attachCsToCreatures) SetFieldOrProp(players[i].Creature, "<CombatState>k__BackingField", cs);
            }
        }
        if (attachCsToCreatures && enemies != null)
        {
            for (int i = 0; i < enemies.Count; i++)
            {
                if (enemies[i] != null) SetFieldOrProp(enemies[i], "<CombatState>k__BackingField", cs);
            }
        }
        SetFieldOrProp(cs, "_allies", allies);
        SetFieldOrProp(cs, "<Allies>k__BackingField", allies);
        SetFieldOrProp(cs, "_players", players);
        SetFieldOrProp(cs, "<Players>k__BackingField", players);
        SetFieldOrProp(cs, "_enemies", enemies);
        SetFieldOrProp(cs, "<Enemies>k__BackingField", enemies);
        SetFieldOrProp(cs, "<RoundNumber>k__BackingField", 1);
        SetFieldOrProp(cs, "_roundNumber", 1);
        return cs;
    }

    private static bool CallShouldBlockPureOverblockOverride(
        bool hasSynergy, double top0Net, double candNet, bool top0Fatal, bool candFatal,
        double top0Dmg, double candDmg, int top0Kills, int candKills,
        double top0Util, double candUtil, int top0Blk, int candBlk)
    {
        Type reranker = typeof(NativeTacticalRlEngine).Assembly.GetType("AiTeammate.CombatCrossAttnReranker5_226");
        MethodInfo mi = reranker.GetMethod("ShouldBlockPureOverblockOverride", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (bool)mi.Invoke(null, new object[] {
            hasSynergy, top0Net, candNet, top0Fatal, candFatal,
            top0Dmg, candDmg, top0Kills, candKills, top0Util, candUtil, top0Blk, candBlk
        });
    }

    private static double CallComputePureOverblockPenalty(double remInc, int baseBlk, int totalBlk, bool hasSyn, bool cleared, int pureSteps)
    {
        MethodInfo mi = typeof(NativeTacticalRlEngine).GetMethod("ComputePureOverblockPenalty", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (double)mi.Invoke(null, new object[] { remInc, baseBlk, totalBlk, hasSyn, cleared, pureSteps });
    }

    private static bool CallHasRetentionOrConversion(Player p, LearnedValueStore.SimCombatOverlay sim)
    {
        MethodInfo mi = typeof(NativeTacticalRlEngine).GetMethod("HasBlockRetentionOrConversionSynergy", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (bool)mi.Invoke(null, new object[] { p, sim });
    }

    private static bool CallIsPureVanillaBlockSkill(CardModel c)
    {
        MethodInfo mi = typeof(NativeTacticalRlEngine).GetMethod("IsPureVanillaBlockSkill", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (bool)mi.Invoke(null, new object[] { c });
    }

    private static bool CallIsAllowedOpenerInterleaveCard(CardModel c, bool mateHasWeak)
    {
        MethodInfo mi = typeof(LocalDuoHost).GetMethod("IsAllowedOpenerInterleaveCard", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (bool)mi.Invoke(null, new object[] { c, mateHasWeak });
    }

    private static double CallEffectiveDefenseBlockCredit(double remInc, int baseBlk, int simBlk, bool hasSyn)
    {
        MethodInfo mi = typeof(NativeTacticalRlEngine).GetMethod("ComputeEffectiveDefenseBlockCredit", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (double)mi.Invoke(null, new object[] { remInc, baseBlk, simBlk, hasSyn });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunAll()
    {
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        var engine = new NativeTacticalRlEngine();

        // ---------------------------------------------------------------------------------
        // Case 1: Weak-first scheduler + Enemy 16 -> Weak -> 12 -> Warrior picks Shrug(8)+Defend(5)+Strike(6)
        // ---------------------------------------------------------------------------------
        // 1a. Verify CoopPhaseScheduler5_232 TeamSetup prioritizes HasPlayableWeakOrAtkDown (P3 Hunter) before other TeamSetup (P2 Bash)
        var teamActors = new List<CoopPhaseScheduler5_232.ActorPhaseSnapshot>
        {
            new CoopPhaseScheduler5_232.ActorPhaseSnapshot
            {
                NetId = 2UL, IsAlive = true, IsReadyToEndTurn = false,
                HasPlayableTeamSetup = true, HasPlayableWeakOrAtkDown = false, HasAnyPlayableAction = true
            },
            new CoopPhaseScheduler5_232.ActorPhaseSnapshot
            {
                NetId = 3UL, IsAlive = true, IsReadyToEndTurn = false,
                HasPlayableTeamSetup = true, HasPlayableWeakOrAtkDown = true, HasAnyPlayableAction = true
            }
        };
        var sched = CoopPhaseScheduler5_232.SelectNextActorCore(teamActors, teamActors, false, 0UL, 0UL, null, null, null, 0L);
        Assert(sched.Phase == CoopPhaseScheduler5_232.CoopTurnPhase.TeamSetup && sched.ChosenNetId == 3UL && sched.Reason == "team_setup_weak_first",
            "CoopPhaseScheduler5_232 prioritizes HasPlayableWeakOrAtkDown actor P3 first in TeamSetup (got P" + sched.ChosenNetId + " " + sched.Reason + ")");

        // Check HasPlayableWeakOrAtkDownAgainstBoard real card detection
        var pTmp = MakePlayer(3UL, 1, new List<CardModel>());
        var csWeakBoard = MakeCombatState(new List<Player> { pTmp }, new List<Creature> { MakeAttackingEnemy(50, 16, null) }, false);
        var neuCard = MakeRealCard(typeof(Neutralize), "NEUTRALIZE", CardType.Attack, TargetType.AnyEnemy, 0, 3, 0, 0, 1, pTmp);
        Assert(CoopPhaseScheduler5_232.HasPlayableWeakOrAtkDownAgainstBoard(csWeakBoard, neuCard),
            "Neutralize against attacking unweakened enemy detects WeakOrAtkDown=true");

        // 1b. Simulated Warrior P2 after Hunter weakened enemy to 12 incoming dmg (16 * 0.75 = 12):
        // Warrior has 3 Energy, ShrugItOff(8), Defend(5), Strike(6), Defend(5)
        var p1Case1 = MakePlayer(1UL, 3, new List<CardModel>());
        var p2Case1 = MakePlayer(2UL, 3, new List<CardModel>());
        var shrug1 = MakeRealCard(typeof(ShrugItOff), "SHRUG_IT_OFF", CardType.Skill, TargetType.Self, 1, 0, 8, 1, 0, p2Case1);
        var def1a = MakeRealCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, 1, 0, 5, 0, 0, p2Case1);
        var def1b = MakeRealCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, 1, 0, 5, 0, 0, p2Case1);
        var str1 = MakeRealCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, 0, 0, p2Case1);
        ((List<CardModel>)p2Case1.PlayerCombatState.Hand.Cards).AddRange(new CardModel[] { def1a, shrug1, str1, def1b });
        // Base 16 + WeakPower already active -> incoming 12 (attached to cs)
        var enemyCase1 = MakeAttackingEnemy(60, 16, null);
        AddPower(enemyCase1, MakePower<WeakPower>(1, enemyCase1));
        var csCase1 = MakeCombatState(new List<Player> { p1Case1, p2Case1 }, new List<Creature> { enemyCase1 }, false);

        var plan1 = engine.DecideLiveDetailed(csCase1, p2Case1);
        int blkPlayed1 = 0;
        int atkPlayed1 = 0;
        bool hasShrug1 = false;
        for (int i = 0; i < plan1.Count; i++)
        {
            var st = plan1[i];
            if (st == null || st.CardModel == null) continue;
            string cid = st.CardModel.Id != null ? st.CardModel.Id.Entry : "";
            if (cid == "SHRUG_IT_OFF") { hasShrug1 = true; blkPlayed1 += 8; }
            else if (cid == "DEFEND_IRONCLAD") blkPlayed1 += 5;
            else if (cid == "STRIKE_IRONCLAD") atkPlayed1 += 1;
        }
        Assert(hasShrug1 && blkPlayed1 == 13 && atkPlayed1 == 1,
            "Case 1 (weakened 12 incoming, 3E): picks Shrug(8)+Defend(5)+Strike(6) = 13 block + 1 Strike (got blk=" + blkPlayed1 + ", strikes=" + atkPlayed1 + ")");

        // ---------------------------------------------------------------------------------
        // Case 2: Weak -> 8 incoming dmg (base 11 -> floor(11*0.75)=8), 2 Energy -> Shrug(8)+Strike(6)
        // ---------------------------------------------------------------------------------
        var p2Case2 = MakePlayer(2UL, 2, new List<CardModel>());
        var shrug2 = MakeRealCard(typeof(ShrugItOff), "SHRUG_IT_OFF", CardType.Skill, TargetType.Self, 1, 0, 8, 1, 0, p2Case2);
        var def2 = MakeRealCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, 1, 0, 5, 0, 0, p2Case2);
        var str2 = MakeRealCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, 0, 0, p2Case2);
        ((List<CardModel>)p2Case2.PlayerCombatState.Hand.Cards).AddRange(new CardModel[] { def2, shrug2, str2 });
        var enemyCase2 = MakeAttackingEnemy(60, 11, null);
        AddPower(enemyCase2, MakePower<WeakPower>(1, enemyCase2));
        var csCase2 = MakeCombatState(new List<Player> { p1Case1, p2Case2 }, new List<Creature> { enemyCase2 }, false);

        var plan2 = engine.DecideLiveDetailed(csCase2, p2Case2);
        int blkPlayed2 = 0;
        int atkPlayed2 = 0;
        bool hasDef2 = false;
        for (int i = 0; i < plan2.Count; i++)
        {
            var st = plan2[i];
            if (st == null || st.CardModel == null) continue;
            string cid = st.CardModel.Id != null ? st.CardModel.Id.Entry : "";
            if (cid == "SHRUG_IT_OFF") blkPlayed2 += 8;
            else if (cid == "DEFEND_IRONCLAD") { hasDef2 = true; blkPlayed2 += 5; }
            else if (cid == "STRIKE_IRONCLAD") atkPlayed2 += 1;
        }
        Assert(blkPlayed2 == 8 && atkPlayed2 == 1 && !hasDef2,
            "Case 2 (weakened 8 incoming, 2E): picks Shrug(8)+Strike(6) = 8 block + 6 dmg, NO overblock Defend (got blk=" + blkPlayed2 + ", strikes=" + atkPlayed2 + ")");

        // ---------------------------------------------------------------------------------
        // Case 3: P1 Vulnerable must NOT contaminate P2 incoming damage snapshot; LocalContext.NetId restored
        // ---------------------------------------------------------------------------------
        var p1Vuln = MakePlayer(1UL, 3, new List<CardModel>());
        var p2Clean = MakePlayer(2UL, 3, new List<CardModel>());
        AddPower(p1Vuln.Creature, MakePower<VulnerablePower>(2, p1Vuln.Creature));
        var enemyCase3 = MakeAttackingEnemy(50, 12, null);
        var csCase3 = MakeCombatState(new List<Player> { p1Vuln, p2Clean }, new List<Creature> { enemyCase3 }, true);
        var atkIntent3 = (AttackIntent)enemyCase3.Monster.NextMove.Intents[0];

        ulong? savedCtx = LocalContext.NetId;
        try
        {
            LocalContext.NetId = 1UL; // Local context is P1 (who is Vulnerable -> 18)
            var allPlayersList = new List<Creature> { p1Vuln.Creature, p2Clean.Creature };
            double rawPollutedP2 = LearnedValueStore.ComputeEnemyAttackIntentDamage(atkIntent3, allPlayersList, enemyCase3, false);
            double dmgSeenAsP1 = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(atkIntent3, p1Vuln, csCase3, enemyCase3, false);
            double dmgSeenAsP2 = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(atkIntent3, p2Clean, csCase3, enemyCase3, false);
            ulong? afterNetId = LocalContext.NetId;
            Assert(Math.Abs(rawPollutedP2 - 18.0) < 0.01
                && Math.Abs(dmgSeenAsP1 - 18.0) < 0.01
                && Math.Abs(dmgSeenAsP2 - 12.0) < 0.01
                && afterNetId == 1UL,
                "Case 3 (P1 Vulnerable isolation): legacy list returned " + rawPollutedP2 + ", P1=" + dmgSeenAsP1 + ", P2 isolated=" + dmgSeenAsP2 + ", LocalContext.NetId restored to " + afterNetId);
        }
        finally
        {
            LocalContext.NetId = savedCtx;
        }

        // ---------------------------------------------------------------------------------
        // Case 4: Block retention/conversion synergy exemptions & pure-overblock constraints
        // ---------------------------------------------------------------------------------
        // 4a. BarricadePower
        var pBar = MakePlayer(2UL, 3, new List<CardModel>());
        AddPower(pBar.Creature, MakePower<BarricadePower>(1, pBar.Creature));
        Assert(CallHasRetentionOrConversion(pBar, null), "Exemption: BarricadePower recognized");

        // 4b. BlurPower
        var pBlurPow = MakePlayer(2UL, 3, new List<CardModel>());
        AddPower(pBlurPow.Creature, MakePower<BlurPower>(1, pBlurPow.Creature));
        Assert(CallHasRetentionOrConversion(pBlurPow, null), "Exemption: BlurPower recognized");

        // 4c. Calipers Relic
        var pCal = MakePlayer(2UL, 3, new List<CardModel>());
        ((List<RelicModel>)pCal.Relics).Add(MakeRelic("CALIPERS"));
        Assert(CallHasRetentionOrConversion(pCal, null), "Exemption: Calipers relic recognized");

        // 4d. BodySlam in hand
        var pBody = MakePlayer(2UL, 3, new List<CardModel>());
        var bodyCard = MakeRealCard(typeof(BodySlam), "BODY_SLAM", CardType.Attack, TargetType.AnyEnemy, 1, 0, 0, 0, 0, pBody);
        ((List<CardModel>)pBody.PlayerCombatState.Hand.Cards).Add(bodyCard);
        Assert(CallHasRetentionOrConversion(pBody, null), "Exemption: BODY_SLAM in hand recognized");

        // 4e. JuggernautPower (both creature power & sim.SimJuggernautAmount)
        var pJug = MakePlayer(2UL, 3, new List<CardModel>());
        AddPower(pJug.Creature, MakePower<JuggernautPower>(5, pJug.Creature));
        Assert(CallHasRetentionOrConversion(pJug, null), "Exemption: JuggernautPower recognized");
        var simJug = new LearnedValueStore.SimCombatOverlay { SimJuggernautAmount = 5 };
        Assert(CallHasRetentionOrConversion(MakePlayer(2UL, 3, new List<CardModel>()), simJug), "Exemption: SimJuggernautAmount > 0 recognized");

        // 4f. Blur played in SimPlayedCards
        var pPlain = MakePlayer(2UL, 3, new List<CardModel>());
        var simBlur = new LearnedValueStore.SimCombatOverlay();
        simBlur.SimPlayedCards.Add(MakeRealCard(typeof(Blur), "BLUR", CardType.Skill, TargetType.Self, 1, 0, 5, 0, 0, pPlain));
        Assert(CallHasRetentionOrConversion(pPlain, simBlur), "Exemption: Blur in SimPlayedCards recognized");
        Assert(!CallHasRetentionOrConversion(pPlain, null), "Non-synergy plain player returns HasRetention=false");

        // 4g. ComputePureOverblockPenalty & ComputeEffectiveDefenseBlockCredit & Rerank override guard
        Assert(Math.Abs(CallComputePureOverblockPenalty(8.0, 0, 18, true, false, 2)) < 0.0001,
            "ComputePureOverblockPenalty returns 0.0 when synergy exemption is true");
        double pen5 = CallComputePureOverblockPenalty(8.0, 0, 13, false, false, 1);
        double pen30 = CallComputePureOverblockPenalty(0.0, 0, 30, false, true, 1);
        Assert(pen5 > 0.0 && pen5 < 6.0 && pen30 < 6.0,
            "ComputePureOverblockPenalty restrained (>0 on 5 excess: " + pen5 + ", and capped < 6.0 on 30 excess: " + pen30 + ")");
        double creditCapped = CallEffectiveDefenseBlockCredit(12.0, 0, 18, false);
        double creditSyn = CallEffectiveDefenseBlockCredit(12.0, 0, 18, true);
        Assert(Math.Abs(creditCapped - 12.0) < 0.01 && Math.Abs(creditSyn - 18.0) < 0.01,
            "ComputeEffectiveDefenseBlockCredit caps overblock to remainingIncoming=12 without synergy and preserves 18 with synergy");

        bool blkOverride = CallShouldBlockPureOverblockOverride(false, 0.0, 0.0, false, false, 6.0, 0.0, 0, 0, 3.2, 3.2, 13, 18);
        bool allowSynergyOverride = CallShouldBlockPureOverblockOverride(true, 0.0, 0.0, false, false, 6.0, 0.0, 0, 0, 3.2, 3.2, 13, 18);
        bool allowMoreDmgOverride = CallShouldBlockPureOverblockOverride(false, 0.0, 0.0, false, false, 6.0, 9.0, 0, 0, 3.2, 3.2, 13, 18);
        Assert(blkOverride && !allowSynergyOverride && !allowMoreDmgOverride,
            "ShouldBlockPureOverblockOverride blocks pure-overblock swap while allowing synergy or higher-damage candidates");

        // ---------------------------------------------------------------------------------
        // Case 5: p1-opener-first skips pure vanilla Defend when teammate has playable Weak, allows Draw/Power/Debuff
        // ---------------------------------------------------------------------------------
        var p2Check = MakePlayer(2UL, 3, new List<CardModel>());
        var pureDef = MakeRealCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, 1, 0, 5, 0, 0, p2Check);
        var shrugCard = MakeRealCard(typeof(ShrugItOff), "SHRUG_IT_OFF", CardType.Skill, TargetType.Self, 1, 0, 8, 1, 0, p2Check);
        var barCard = MakeRealCard(typeof(Barricade), "BARRICADE", CardType.Power, TargetType.Self, 3, 0, 0, 0, 0, p2Check);
        var pureAtk = MakeRealCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, 0, 0, p2Check);
        var debuffAtk = MakeRealCard(typeof(Neutralize), "NEUTRALIZE", CardType.Attack, TargetType.AnyEnemy, 0, 3, 0, 0, 1, p2Check);

        Assert(CallIsPureVanillaBlockSkill(pureDef) && !CallIsPureVanillaBlockSkill(shrugCard) && !CallIsPureVanillaBlockSkill(barCard),
            "IsPureVanillaBlockSkill distinguishes Defend from draw-block Shrug and Power Barricade");
        Assert(!CallIsAllowedOpenerInterleaveCard(pureDef, true)
            && CallIsAllowedOpenerInterleaveCard(pureDef, false)
            && CallIsAllowedOpenerInterleaveCard(shrugCard, true)
            && CallIsAllowedOpenerInterleaveCard(barCard, true)
            && CallIsAllowedOpenerInterleaveCard(debuffAtk, true)
            && !CallIsAllowedOpenerInterleaveCard(pureAtk, true),
            "IsAllowedOpenerInterleaveCard suppresses pure vanilla Defend before teammate Weak while allowing Shrug/Power/Debuff");

        Console.WriteLine(string.Format("C# Summary: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    btr_cs = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")
    p2_cs = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8")
    rerank_cs = (REPO / "src" / "CombatCrossAttnReranker5_226.cs").read_text(encoding="utf-8")
    sched_cs = (REPO / "src" / "CoopPhaseScheduler5_232.cs").read_text(encoding="utf-8")
    ldh_cs = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")

    # 1. Static source-contract checks
    nnue_cs = (REPO / "src" / "CombatNnueEvaluator5_193.cs").read_text(encoding="utf-8")
    nnue_feat_slice = slice_between(nnue_cs, "public static void ExtractFeatures(", "public static double TerminalResidual(")
    check(
        "dst[2] = selfBlock / 60f;" in nnue_feat_slice
        and "dst[25] = (float)Math.Max(0.0, netIncoming) / 60f;" in nnue_feat_slice
        and "dst[26] = (float)Math.Max(0.0, rawIncoming) / 60f;" in nnue_feat_slice,
        "CombatNnueEvaluator5_193.cs feature extraction & scaling formulas preserved",
    )

    rerank_feat_slice = slice_between(rerank_cs, "public static double EvaluateCandidateResidual(", "public static NativeTacticalRlEngine.BeamNode RerankTopK(")
    check("ComputeEnemyAttackIntentDamageForActor(ai, actor, cs, e, false)" in rerank_feat_slice,
          "CombatCrossAttnReranker5_226.EvaluateCandidateResidual switches baseInc to ComputeEnemyAttackIntentDamageForActor")
    check("Clamp01(enemyInc / 50.0)" in rerank_feat_slice and "Clamp01(selfNetLoss / 40.0)" in rerank_feat_slice,
          "CombatCrossAttnReranker5_226 feature scaling denominators preserved")

    for_actor_slice = slice_between(btr_cs, "public static double ComputeEnemyAttackIntentDamageForActor(", "public static double ApplyCombatAttackIntentModifiers(")
    check("LocalContext.NetId = actor.NetId;" in for_actor_slice
          and "finally" in for_actor_slice
          and "LocalContext.NetId = prevNetId;" in for_actor_slice
          and "!ObserverMode.IsObserverOnlyActive()" in for_actor_slice,
          "ComputeEnemyAttackIntentDamageForActor isolates LocalContext.NetId in try/finally with ObserverMode guard")

    eval_beam_slice = slice_between(p2_cs, "public static double EvaluateTerminalBeamScore(", "public static bool ActorHasEmergencySurvival(")
    surv_slice = slice_between(p2_cs, "public static bool DoesBeamNodeSurvive(", "public static double EvaluateLastStandBeamScore(")
    decide_core_slice = slice_between(p2_cs, "private List<NativePlannedAction> DecideLiveDetailedCore(", "private static float SafeReadDynamicVarFloat(")
    def_metric_slice = slice_between(p2_cs, "private static double ComputeDefenseSupportMetric(", "public static List<BeamNode> SelectTopKDiverseCandidates(")
    score_card_slice = slice_between(btr_cs, "public static double ScoreCombatCardPlay(", "public static int CountIncomingPoweredAttackHits(")

    check("ComputeEnemyAttackIntentDamageForActor(ai, actor, cs, e, false)" in eval_beam_slice,
          "EvaluateTerminalBeamScore uses ComputeEnemyAttackIntentDamageForActor")
    check("ComputeEnemyAttackIntentDamageForActor(ai, actor, cs, e, false)" in surv_slice,
          "DoesBeamNodeSurvive uses ComputeEnemyAttackIntentDamageForActor")
    check("LocalContext.NetId = p2.NetId;" in decide_core_slice and "finally" in decide_core_slice,
          "DecideLiveDetailedCore protects LocalContext.NetId across all paths")
    check("ComputeEnemyAttackIntentDamageForActor(ai, actor, cs, e, simWeak)" in score_card_slice,
          "ScoreCombatCardPlay uses ComputeEnemyAttackIntentDamageForActor")
    check("ComputeEffectiveDefenseBlockCredit" in def_metric_slice and "HasBlockRetentionOrConversionSynergy" in def_metric_slice,
          "ComputeDefenseSupportMetric caps overblock via ComputeEffectiveDefenseBlockCredit when no synergy")
    check("ComputePureOverblockPenalty(" in eval_beam_slice and "- pureOverblockPenalty5276" in eval_beam_slice,
          "EvaluateTerminalBeamScore subtracts restrained pureOverblockPenalty5276")
    check("ShouldBlockPureOverblockOverride(" in rerank_cs,
          "CombatCrossAttnReranker5_226.RerankTopK calls ShouldBlockPureOverblockOverride")
    check("HasPlayableWeakOrAtkDown" in sched_cs and "team_setup_weak_first" in sched_cs,
          "CoopPhaseScheduler5_232 prioritizes HasPlayableWeakOrAtkDown inside TeamSetup")
    check("HasAnyTeammatePlayableWeakOrAtkDown" in ldh_cs and "IsAllowedOpenerInterleaveCard" in ldh_cs,
          "LocalDuoHost p1-opener-first checks teammate Weak before interleaving pure vanilla Defend")

    # C# 5 safety on added slices
    helpers_p2 = slice_between(p2_cs, "private static bool MatchesOverblockSynergyCard(", "public static List<BeamNode> SelectTopKDiverseCandidates(")
    weak_sched = slice_between(sched_cs, "public static bool IsWeakOrAtkDownCard(", "public static bool IsTeamSetupCard(")
    opener_ldh = slice_between(ldh_cs, "internal static bool IsAllowedOpenerInterleaveCard(", "private static double _stuckActionsSince")
    rerank_tail = slice_between(rerank_cs, "internal static bool ShouldBlockPureOverblockOverride(", "static double ReadDouble(")
    combined = "\n".join([for_actor_slice, helpers_p2, weak_sched, opener_ldh, rerank_tail])
    stripped = strip_comments_and_strings(combined)
    for tok in ("?.", "?[", "nameof(", "out var ", "out _", "??="):
        check(tok not in stripped, f"Directive #5.276 slices C# 5 safe (no '{tok}')")
    check('$\"' not in combined, "Directive #5.276 slices C# 5 safe (no '$\"')")

    # Dual-side DLL SHA-256 & protected assets
    check(REPO_DLL.exists() and GAME_DLL.exists() and sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
          f"Dual-side AiTeammate.dll SHA256 identical ({GAME_DLL})")
    git_out = subprocess.run(["git", "-C", str(REPO), "status", "--porcelain"], capture_output=True, text=True, check=True).stdout
    for protected in ("card_scores.json", "SpireStrategist.dll", "CombatSolver.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(protected not in git_out, f"Protected asset '{protected}' untouched in git status")

    # 2. Offline C# test harness
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5276Runner.cs"
    exe_path = scratch_bin / "Test5276Runner.exe"
    rc_path = scratch_bin / "Test5276Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Runtime.Serialization.Formatters.dll",
            "System.ComponentModel.Primitives.dll", "System.Console.dll",
            "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{REPO_DLL}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    proc = subprocess.run(
        [DOTNET, "exec", "--additionalprobingpath", str(STS2_DIR), "--additionalprobingpath", str(REPO_DLL.parent), str(exe_path)],
        check=False,
    )
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    check(proc.returncode == 0, f"C# Test5276Runner exited rc={proc.returncode}")

    print(f"\n[test_5_276_coop_overblock_and_weak_sync] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
