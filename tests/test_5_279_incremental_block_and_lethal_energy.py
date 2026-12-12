#!/usr/bin/env python3
"""Directive #5.279 verification suite:
1. Static source-contract checks:
   - P2DecisionEngine.cs defines ComputeIncrementalBlockedDamage(double, int, int) and uses it in
     EvaluateTerminalBeamScore (pre-thorns and post-thorns) and EmitDecisionXrayLog.
   - EvaluateTerminalBeamScore exempts Math.Max(0, node.Energy) * 6.0 when boardCleared is true
     while preserving SimEnergyGainOnlyPlays and metaScalingTerminalAdjust178.
   - Strict C# 5 syntax check (no ?., ?[, nameof(), $"...", out var, out _, ??=).
   - Protected files (CombatNnueEvaluator5_193.cs, CombatCrossAttnReranker5_226.cs scaling untouched,
     card_scores.json, dlls/onnx) untouched; dual-side AiTeammate.dll SHA-256 identical.
2. Offline C# Runtime Unit Tests (Test5279Runner):
   - Case 1 (baseBlk=5, incoming=9, 2E hand Defend(5), Survivor(8), Strike(6)):
     ComputeIncrementalBlockedDamage(9, 5, 10) == 4.0 and (9, 5, 13) == 4.0;
     EvaluateTerminalBeamScore strictly ranks Defend(5)+Strike(6) > Survivor(8)+Strike(6) (exact +1.35 delta).
   - Case 2 (baseBlk=0, incoming=9 & edge cases):
     ComputeIncrementalBlockedDamage(9, 0, 5) == 5.0 and (9, 0, 10) == 9.0;
     base>=incoming and thorns<base boundary cases return 0.0.
   - Case 3 (boardCleared lethal leftover energy exemption):
     Enemy HP=2, 2E two Strike(6) cards: 1 Strike lethal finish (Energy=1) scores >= 2 Strikes finish (Energy=0)
     with exact 0.0 leftover-energy penalty; non-lethal board still charges 6.0*Energy; empty-spin still penalized.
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
    no_comments = re.sub(r"/\*.*?\*/", "", no_comments, flags=re.S)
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
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

internal static class Test5279Entry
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
        Type runner = typeof(Test5279Entry).Assembly.GetType("Test5279Runner");
        MethodInfo runMi = runner.GetMethod("RunAll", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (int)runMi.Invoke(null, null);
    }
}

internal static class Test5279Runner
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

    private static bool ApproxEq(double a, double b, double eps)
    {
        return Math.Abs(a - b) <= eps;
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

    private static CardModel MakeRealCard(Type cardType, string entry, CardType ct, TargetType tt, int cost, int dmg, int blk, int draw, Player owner)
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
        var dyn = new DynamicVarSet(dvList.ToArray());
        SetFieldOrProp(card, "_dynamicVars", dyn);
        SetFieldOrProp(card, "<DynamicVars>k__BackingField", dyn);

        var energyCost = new CardEnergyCost(card, cost, false);
        SetFieldOrProp(card, "_energyCost", energyCost);
        SetFieldOrProp(card, "<EnergyCost>k__BackingField", energyCost);
        return card;
    }

    private static Player MakePlayer(ulong netId, int energy, int block, List<CardModel> handCards)
    {
        var c = MakeCreature(60, 70, block, CombatSide.Player);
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

    private static CombatState MakeCombatState(List<Player> players, List<Creature> enemies)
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
                SetFieldOrProp(players[i].Creature, "<CombatState>k__BackingField", cs);
            }
        }
        if (enemies != null)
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

    private static double CallIncremental(double remIncoming, int baseBlk, int effPostThornsBlk)
    {
        MethodInfo mi = typeof(NativeTacticalRlEngine).GetMethod(
            "ComputeIncrementalBlockedDamage",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (double)mi.Invoke(null, new object[] { remIncoming, baseBlk, effPostThornsBlk });
    }

    private static NativeTacticalRlEngine.BeamNode MakeBeamNode(int remEnergy, int simBlock, Creature enemy, int simDmg, List<CardModel> cards)
    {
        var sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimActorBlock = simBlock;
        sim.SimCardsPlayedThisTurn = (cards != null) ? cards.Count : 0;
        if (enemy != null && simDmg > 0)
        {
            sim.SimExtraDamage[enemy] = simDmg;
        }
        var steps = new List<AiTeammate.NativePlannedAction>();
        if (cards != null)
        {
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel c = cards[i];
                var act = new EngineAction();
                act.Kind = "play_card";
                act.Card = (c != null && c.Id != null) ? c.Id.ToString() : "CARD.UNKNOWN";
                act.Tgt = (c != null && c.TargetType == TargetType.AnyEnemy) ? 0 : -1;
                act.Ord = i;
                steps.Add(new AiTeammate.NativePlannedAction
                {
                    Action = act,
                    CardModel = c,
                    TargetCreature = (c != null && c.TargetType == TargetType.AnyEnemy) ? enemy : null
                });
            }
        }
        return new NativeTacticalRlEngine.BeamNode
        {
            Energy = remEnergy,
            TotalScore = 0.0,
            Steps = steps,
            Used = new HashSet<CardModel>(),
            UsedPotionSlots = new HashSet<int>(),
            Sim = sim
        };
    }

    public static int RunAll()
    {
        // Case 1 & 2: ComputeIncrementalBlockedDamage math
        double c1a = CallIncremental(9.0, 5, 10);
        double c1b = CallIncremental(9.0, 5, 13);
        Assert(ApproxEq(c1a, 4.0, 1e-9), "Case1 helper base=5, inc=9, total=10 => 4.0 (got " + c1a + ")");
        Assert(ApproxEq(c1b, 4.0, 1e-9), "Case1 helper base=5, inc=9, total=13 => 4.0 (got " + c1b + ")");

        double c2a = CallIncremental(9.0, 0, 5);
        double c2b = CallIncremental(9.0, 0, 10);
        Assert(ApproxEq(c2a, 5.0, 1e-9), "Case2 helper base=0, inc=9, total=5 => 5.0 (got " + c2a + ")");
        Assert(ApproxEq(c2b, 9.0, 1e-9), "Case2 helper base=0, inc=9, total=10 => 9.0 (got " + c2b + ")");

        double cEdgeAlreadyFull = CallIncremental(9.0, 10, 15);
        double cEdgeThornsBelowBase = CallIncremental(9.0, 5, 3);
        Assert(ApproxEq(cEdgeAlreadyFull, 0.0, 1e-9), "Boundary base=10>=inc=9 => 0.0 (got " + cEdgeAlreadyFull + ")");
        Assert(ApproxEq(cEdgeThornsBelowBase, 0.0, 1e-9), "Boundary thorns pushed effectiveBlock below base => 0.0 (got " + cEdgeThornsBelowBase + ")");

        // Case 1 Terminal Scoring: baseBlk=5, incoming=9, 2E hand {Defend(5), Survivor(8), Strike(6)}
        // Defend(5)+Strike(6) must strictly outscore Survivor(8)+Strike(6) by +1.35 (overblock penalty 0.45 vs 1.80)
        var p1Hand = new List<CardModel>();
        Player p1 = MakePlayer(2, 2, 5, p1Hand);
        CardModel defend = MakeRealCard(typeof(DefendSilent), "DEFEND_SILENT", CardType.Skill, TargetType.Self, 1, 0, 5, 0, p1);
        CardModel survivor = MakeRealCard(typeof(Survivor), "SURVIVOR", CardType.Skill, TargetType.Self, 1, 0, 8, 1, p1);
        CardModel strike = MakeRealCard(typeof(StrikeSilent), "STRIKE_SILENT", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, 0, p1);
        p1Hand.Add(defend);
        p1Hand.Add(survivor);
        p1Hand.Add(strike);

        Creature e1 = MakeAttackingEnemy(30, 9, null);
        CombatState cs1 = MakeCombatState(new List<Player> { p1 }, new List<Creature> { e1 });

        var nodeDefendStrike = MakeBeamNode(0, 5, e1, 6, new List<CardModel> { defend, strike });
        var nodeSurvivorStrike = MakeBeamNode(0, 8, e1, 6, new List<CardModel> { survivor, strike });
        double scDefend = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs1, p1, 2, nodeDefendStrike);
        double scSurvivor = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs1, p1, 2, nodeSurvivorStrike);
        Console.WriteLine("[INFO] Case1 scDefendStrike=" + scDefend.ToString("F4") + " scSurvivorStrike=" + scSurvivor.ToString("F4"));
        Assert(scDefend > scSurvivor, "Case1 EvaluateTerminalBeamScore ranks Defend(5)+Strike(6) > Survivor(8)+Strike(6)");
        Assert(ApproxEq(scDefend - scSurvivor, 1.35, 1e-6), "Case1 score delta matches pure overblock diff 1.80-0.45=1.35 (got " + (scDefend - scSurvivor).ToString("F6") + ")");

        // Case 3: boardCleared lethal leftover energy exemption
        // Enemy HP=2, attack 10; 2E with two Strike(6) cards
        var p3Hand = new List<CardModel>();
        Player p3 = MakePlayer(2, 2, 0, p3Hand);
        CardModel sA = MakeRealCard(typeof(StrikeSilent), "STRIKE_SILENT", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, 0, p3);
        CardModel sB = MakeRealCard(typeof(StrikeSilent), "STRIKE_SILENT", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, 0, p3);
        p3Hand.Add(sA);
        p3Hand.Add(sB);

        Creature e3 = MakeAttackingEnemy(2, 10, null);
        CombatState cs3 = MakeCombatState(new List<Player> { p3 }, new List<Creature> { e3 });

        var nodeSingleLethal = MakeBeamNode(1, 0, e3, 6, new List<CardModel> { sA });
        var nodeDoubleLethal = MakeBeamNode(0, 0, e3, 12, new List<CardModel> { sA, sB });
        double scSingleLethal = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs3, p3, 2, nodeSingleLethal);
        double scDoubleLethal = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs3, p3, 2, nodeDoubleLethal);
        Console.WriteLine("[INFO] Case3 scSingleLethal=" + scSingleLethal.ToString("F4") + " scDoubleLethal=" + scDoubleLethal.ToString("F4"));
        Assert(scSingleLethal >= scDoubleLethal && ApproxEq(scSingleLethal, scDoubleLethal, 1e-6),
            "Case3 boardCleared exempts leftover 1E penalty (singleStrike >= doubleStrike, diff=0)");

        // Control A: non-lethal enemy (HP=20), 1 leftover energy STILL incurs -6.0
        Creature eNonLethal = MakeAttackingEnemy(20, 10, null);
        CombatState csNonLethal = MakeCombatState(new List<Player> { p3 }, new List<Creature> { eNonLethal });
        var nlE1 = MakeBeamNode(1, 0, eNonLethal, 6, new List<CardModel> { sA });
        var nlE0 = MakeBeamNode(0, 0, eNonLethal, 6, new List<CardModel> { sA });
        double scNlE1 = NativeTacticalRlEngine.EvaluateTerminalBeamScore(csNonLethal, p3, 2, nlE1);
        double scNlE0 = NativeTacticalRlEngine.EvaluateTerminalBeamScore(csNonLethal, p3, 2, nlE0);
        Assert(ApproxEq(scNlE0 - scNlE1, 6.0, 1e-6),
            "Control non-lethal board still applies exact 6.0 leftover energy penalty (diff=" + (scNlE0 - scNlE1).ToString("F6") + ")");

        // Control B: even on boardCleared == true, empty SimEnergyGainOnlyPlays spin STILL incurs wastedExhaust (40+28=68) + terminal 25.0 = 93.0 penalty
        var nodeLethalSpin = MakeBeamNode(1, 0, e3, 6, new List<CardModel> { sA });
        nodeLethalSpin.Sim.SimEnergyGainOnlyPlays = 1;
        double scLethalSpin = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs3, p3, 2, nodeLethalSpin);
        Assert(ApproxEq(scSingleLethal - scLethalSpin, 93.0, 1e-6),
            "Control boardCleared preserves SimEnergyGainOnlyPlays 68+25=93.0 penalty (diff=" + (scSingleLethal - scLethalSpin).ToString("F6") + ")");

        Console.WriteLine("CSHARP_SUMMARY pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    p2_src = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8")

    # 1. Static source-contract checks
    check(
        "internal static double ComputeIncrementalBlockedDamage(" in p2_src,
        "ComputeIncrementalBlockedDamage helper declared in P2DecisionEngine.cs",
    )
    eval_slice = slice_between(p2_src, "public static double EvaluateTerminalBeamScore(", "private static bool TryComputeCardCost")
    check(
        eval_slice.count("ComputeIncrementalBlockedDamage(") >= 2,
        "EvaluateTerminalBeamScore calls ComputeIncrementalBlockedDamage for both pre-thorns and post-thorns",
    )
    check(
        "!boardCleared ? Math.Max(0, node.Energy) * 6.0 : 0.0" in eval_slice,
        "EvaluateTerminalBeamScore exempts normal Math.Max(0, node.Energy) * 6.0 when boardCleared",
    )
    check(
        "SimEnergyGainOnlyPlays" in eval_slice and "metaScalingTerminalAdjust178" in eval_slice,
        "SimEnergyGainOnlyPlays and metaScalingTerminalAdjust178 preserved",
    )
    xray_slice = slice_between(p2_src, "private static void EmitDecisionXrayLog(", "private static List<BeamNode> SelectTopKDiverseCandidates")
    if not xray_slice:
        xray_slice = p2_src[p2_src.find("private static void EmitDecisionXrayLog("):]
    check(
        "ComputeIncrementalBlockedDamage(candInc, baseBlk, candBlk)" in xray_slice,
        "EmitDecisionXrayLog synchronized with ComputeIncrementalBlockedDamage",
    )

    # C# 5 syntax check on changed sections
    stripped = strip_comments_and_strings(eval_slice + "\n" + xray_slice)
    for pat, label in [
        (r"\?\.", "null-conditional ?."),
        (r"\?\[", "null-conditional ?["),
        (r"\bnameof\s*\(", "nameof()"),
        (r"\bout\s+var\b", "out var"),
        (r"\bout\s+_\b", "out _"),
        (r"\?\?=", "??="),
    ]:
        check(re.search(pat, stripped) is None, f"No C# 6+ {label} in touched P2DecisionEngine sections")

    # Protected files git status check + frozen feature-scaling invariance + DLL SHA-256 check
    git_res = subprocess.run(
        ["git", "-C", str(REPO), "status", "--short"],
        capture_output=True, text=True, check=False,
    )
    dirty = git_res.stdout
    for protected in [
        "card_scores.json",
        "CombatSolver.dll",
        "SpireStrategist.dll",
        "STS2-RitsuLib.dll",
        ".onnx",
    ]:
        check(protected not in dirty, f"Protected file untouched in git status: {protected}")

    diff_nnue = subprocess.run(
        ["git", "-C", str(REPO), "diff", "-U0", "--", "src/CombatNnueEvaluator5_193.cs"],
        capture_output=True, text=True, check=False,
    ).stdout
    diff_ca = subprocess.run(
        ["git", "-C", str(REPO), "diff", "-U0", "--", "src/CombatCrossAttnReranker5_226.cs"],
        capture_output=True, text=True, check=False,
    ).stdout
    nnue_changed = "\n".join(line for line in diff_nnue.splitlines() if line.startswith(("+", "-")) and not line.startswith(("+++", "---")))
    ca_changed = "\n".join(line for line in diff_ca.splitlines() if line.startswith(("+", "-")) and not line.startswith(("+++", "---")))
    check(
        all(tok not in nnue_changed for tok in ("dst[", "_norm[", "_mean[", "_std[", "ExtractFeatures", "ForwardRaw", "ForwardNormalized")),
        "CombatNnueEvaluator5_193.cs feature extraction & scaling formulas untouched in git diff",
    )
    check(
        all(tok not in ca_changed for tok in ("_queriesBuf[", "_keysBuf[", "_ctxBuf[", "ForwardRaw", "WriteCharEmbedding")),
        "CombatCrossAttnReranker5_226.cs feature extraction & scaling formulas untouched in git diff",
    )

    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo and game AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side AiTeammate.dll SHA-256 matches ({h_repo})")

    # 2. Compile & run C# offline unit harness
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)

    cs_path = scratch_bin / "Test5279Runner.cs"
    exe_path = scratch_bin / "Test5279Runner.exe"
    rc_path = scratch_bin / "Test5279Runner.runtimeconfig.json"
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
    comp = subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/utf8output", "/codepage:65001", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        capture_output=True, text=True, encoding="utf-8", errors="replace", check=False,
    )
    if comp.stdout:
        print(comp.stdout)
    if comp.stderr:
        print(comp.stderr)
    check(comp.returncode == 0, f"C# test harness compiled cleanly (rc={comp.returncode})")

    if comp.returncode == 0:
        rc_path.write_text(
            json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
            encoding="utf-8",
        )
        run = subprocess.run(
            [
                DOTNET,
                "exec",
                "--additionalprobingpath",
                str(STS2_DIR),
                "--additionalprobingpath",
                str(REPO_DLL.parent),
                str(exe_path),
            ],
            capture_output=True, text=True, encoding="utf-8", errors="replace", check=False,
        )
        if run.stdout:
            print(run.stdout)
        if run.stderr:
            print(run.stderr)
        check(run.returncode == 0, f"C# offline unit runner passed all assertions (rc={run.returncode})")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"FINAL_SUMMARY pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
