#!/usr/bin/env python3
"""Route 2 Batch 2 (B2-1 & B2-2) Unit Test Suite.

Verifies every Batch 2 contract:
  B2-1:
    1) PlatingPower: PlatingStripBonus returns 0.0 (turn-based decay in sts2.dll), no multi-hit bonus in Act3GlorySemantics.
    2) KaiserCrab SimSurroundedFlipped: BackAttackLeftPower 1.5x incoming removed when ignoreBackAttack=true / SimSurroundedFlipped=true.
    3) ArtifactPower integer counter: 3-stack Artifact absorbs 3 debuffs into SimArtifactSpent without adding SimAddedVulnerable/Weak; 4th debuff lands.
    4) Aeonglass WitheringPresencePower: 6th card increments SimAddedWitherCount and adds +3 blockable turn-end damage.
  B2-2:
    1) ImpaledPower per-target per-hit HitCounter: 3-hit Attack on Impaled target increments SimArrowsReady +1; hitting non-Impaled enemy B does not advance A.
    2) BrightenUp: SimSorrowInHand += 2 and SimJoyInHand += 2.
    3) AllIsWell + BrightenUp: adds 4 * AllIsWell to SimActorBlock.
    4) ExplosiveArrows + Shoot: deals AoE damage to all living enemies.
    5) SerratedArrows + SimAddedImpaled: boosts damage multiplier on newly impaled enemy.
    6) Yah + dislodged arrow: grants +Yah to SimEnergy.
    7) KiVerse + WahBlast / WAH_CHO: adds replay damage and decrements SimKiVerseLeft.
    8) Motif / LostLute + note: triggers first-note draw/auto-play value once.
    9) Encore: sets SimEncoreBudgetLeft and CanPlayCardUnderPowers blocks when budget hits 0.
   10) Yoga / Enrapture: positive SimAllySupportValue for teammates; LockedIn / BlotOutTheSky / WhistlingArrows / Florescence; TunePower terminal penalty when no Ki played.
"""

from __future__ import annotations

import os
import shutil
import subprocess
import tempfile

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
SRC_RC = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\scratch\test_battle_trace_unit.runtimeconfig.json"

CS_CODE = r'''using System;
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
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.ValueProps;

public static class TestRoute2B2
{
    static int Passed = 0;
    static int Failed = 0;

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void SetFieldOrProp(object obj, string name, object val)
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

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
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

    static Creature MakeMonsterCreature(Type monsterType, string entry, int hp, int maxHp, int block, AbstractIntent[] intents)
    {
        var c = MakeCreature(hp, maxHp, block, CombatSide.Enemy);
        var m = (MonsterModel)FormatterServices.GetUninitializedObject(monsterType);
        SetFieldOrProp(m, "<Id>k__BackingField", new ModelId("MONSTER", entry));
        SetFieldOrProp(m, "_id", new ModelId("MONSTER", entry));
        if (intents != null)
        {
            var mv = new MoveState("TEST_MOVE", null, intents);
            SetFieldOrProp(m, "<NextMove>k__BackingField", mv);
            SetFieldOrProp(m, "_nextMove", mv);
        }
        SetFieldOrProp(m, "<Creature>k__BackingField", c);
        SetFieldOrProp(m, "_creature", c);
        SetFieldOrProp(c, "<Monster>k__BackingField", m);
        SetFieldOrProp(c, "_monster", m);
        return c;
    }

    static T MakePower<T>(int amount, Creature owner) where T : PowerModel
    {
        var pw = (T)FormatterServices.GetUninitializedObject(typeof(T));
        SetFieldOrProp(pw, "<Id>k__BackingField", new ModelId("POWER", typeof(T).Name.ToUpperInvariant()));
        SetFieldOrProp(pw, "_amount", amount);
        SetFieldOrProp(pw, "<Amount>k__BackingField", amount);
        if (owner != null)
        {
            SetFieldOrProp(pw, "<Owner>k__BackingField", owner);
            SetFieldOrProp(pw, "_owner", owner);
        }
        return pw;
    }

    static void AddPower(Creature c, PowerModel pw)
    {
        if (pw != null && c != null)
        {
            SetFieldOrProp(pw, "<Owner>k__BackingField", c);
            SetFieldOrProp(pw, "_owner", c);
        }
        var list = c.Powers as IList<PowerModel>;
        if (list == null) { list = new List<PowerModel>(); SetFieldOrProp(c, "_powers", list); }
        list.Add(pw);
    }

    static CharacterModel MakeChar<T>(string entry) where T : CharacterModel
    {
        var ch = (T)FormatterServices.GetUninitializedObject(typeof(T));
        SetFieldOrProp(ch, "<Id>k__BackingField", new ModelId("CHARACTER", entry));
        return ch;
    }

    static Player MakePlayer(ulong netId, int hp, int maxHp, int block, int energy, CharacterModel ch, List<CardModel> handCards)
    {
        var c = MakeCreature(hp, maxHp, block, CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        if (ch != null) SetFieldOrProp(p, "<Character>k__BackingField", ch);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "_energy", energy);
        SetFieldOrProp(pcs, "<Energy>k__BackingField", energy);
        var cards = handCards ?? new List<CardModel>();
        var hand = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(hand, "_cards", cards);
        SetFieldOrProp(hand, "<Cards>k__BackingField", cards);
        SetFieldOrProp(pcs, "<Hand>k__BackingField", hand);
        SetFieldOrProp(pcs, "_hand", hand);
        var draw = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(draw, "_cards", new List<CardModel>());
        SetFieldOrProp(pcs, "<DrawPile>k__BackingField", draw);
        var discard = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(discard, "_cards", new List<CardModel>());
        SetFieldOrProp(pcs, "<DiscardPile>k__BackingField", discard);
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
        return p;
    }

    static CombatState MakeCombatState(List<Player> players, List<Creature> enemies)
    {
        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        var allies = new List<Creature>();
        for (int i = 0; i < players.Count; i++)
            if (players[i] != null && players[i].Creature != null) allies.Add(players[i].Creature);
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

    static CardModel MakeCard(Type cardType, string entry, CardType ct, TargetType tt, int cost, int dmg, int blk, CardTag[] tags, Player owner, params DynamicVar[] extraVars)
    {
        var card = (CardModel)FormatterServices.GetUninitializedObject(cardType);
        SetFieldOrProp(card, "<Id>k__BackingField", new ModelId("CARD", entry));
        SetFieldOrProp(card, "<Type>k__BackingField", ct);
        SetFieldOrProp(card, "_type", ct);
        SetFieldOrProp(card, "<TargetType>k__BackingField", tt);
        SetFieldOrProp(card, "_targetType", tt);
        SetFieldOrProp(card, "<Owner>k__BackingField", owner);
        var dvList = new List<DynamicVar>();
        if (dmg > 0) dvList.Add(new DamageVar(dmg, ValueProp.Move));
        if (blk > 0) dvList.Add(new BlockVar(blk, ValueProp.Move));
        if (extraVars != null) dvList.AddRange(extraVars);
        var dyn = new DynamicVarSet(dvList.ToArray());
        SetFieldOrProp(card, "_dynamicVars", dyn);
        SetFieldOrProp(card, "<DynamicVars>k__BackingField", dyn);
        var energyCost = (CardEnergyCost)FormatterServices.GetUninitializedObject(typeof(CardEnergyCost));
        SetFieldOrProp(energyCost, "_card", card);
        SetFieldOrProp(energyCost, "_base", cost);
        SetFieldOrProp(energyCost, "<Canonical>k__BackingField", cost);
        SetFieldOrProp(card, "_energyCost", energyCost);
        if (tags != null && tags.Length > 0)
        {
            var hs = new HashSet<CardTag>();
            for (int i = 0; i < tags.Length; i++) hs.Add(tags[i]);
            SetFieldOrProp(card, "<Tags>k__BackingField", hs);
            SetFieldOrProp(card, "_tags", hs);
        }
        return card;
    }

    static NativePlannedAction MakeCardAction(CardModel card, Creature target)
    {
        var act = new NativePlannedAction();
        act.CardModel = card;
        act.TargetCreature = target;
        string cardIdStr = card != null && card.Id != null ? card.Id.ToString() : "";
        act.Action = new EngineAction { Kind = "play_card", Card = cardIdStr };
        return act;
    }

    static MethodInfo _mAdvance;
    static MethodInfo _mEvaluateTerminal;
    static MethodInfo _mGuaranteedSurvival;

    static void InitReflection()
    {
        var t = typeof(NativeTacticalRlEngine);
        _mAdvance = t.GetMethod("AdvanceSimStateWithUsed", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        _mEvaluateTerminal = t.GetMethod("EvaluateTerminalBeamScore", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        _mGuaranteedSurvival = t.GetMethod("DoesBeamNodeSurvive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
    }

    static LearnedValueStore.SimCombatOverlay Advance(CombatState cs, Player p, LearnedValueStore.SimCombatOverlay sim, CardModel card, Creature target, int cost)
    {
        var act = MakeCardAction(card, target);
        return (LearnedValueStore.SimCombatOverlay)_mAdvance.Invoke(null, new object[] { cs, p, act, sim, new HashSet<CardModel>() });
    }

    static double EvalTerminal(CombatState cs, Player p, LearnedValueStore.SimCombatOverlay sim)
    {
        var nodeType = typeof(NativeTacticalRlEngine).GetNestedType("BeamNode", BindingFlags.Public | BindingFlags.NonPublic);
        var node = Activator.CreateInstance(nodeType);
        SetFieldOrProp(node, "Sim", sim);
        SetFieldOrProp(node, "Actions", new List<NativePlannedAction>());
        SetFieldOrProp(node, "Score", 0.0);
        return (double)_mEvaluateTerminal.Invoke(null, new object[] { cs, p, 3, node });
    }

    static bool CheckSurvival(CombatState cs, Player p, LearnedValueStore.SimCombatOverlay sim)
    {
        var nodeType = typeof(NativeTacticalRlEngine).GetNestedType("BeamNode", BindingFlags.Public | BindingFlags.NonPublic);
        var node = Activator.CreateInstance(nodeType);
        SetFieldOrProp(node, "Sim", sim);
        SetFieldOrProp(node, "Actions", new List<NativePlannedAction>());
        SetFieldOrProp(node, "Score", 0.0);
        return (bool)_mGuaranteedSurvival.Invoke(null, new object[] { cs, p, node });
    }

    static void TestB2_1_Plating()
    {
        double strip2 = GloryMechanics.PlatingStripBonus(2, 8);
        double strip5 = GloryMechanics.PlatingStripBonus(5, 8);
        Assert(Math.Abs(strip2) < 1e-9 && Math.Abs(strip5) < 1e-9,
            "B2-1a: GloryMechanics.PlatingStripBonus returns 0.0 (turn-based decay)");

        double crabAoe = Act2EliteTactics5_204.EvaluateCrusherRocketAdjustment(true, false, false, false, false, false, false, true, 120, 110, 0);
        Assert(crabAoe > 10.0 && crabAoe < 12.0,
            "B2-1b: Crusher+Rocket AoE keeps >10.0 without inflated Plating strip bonus");
    }

    static void TestB2_1_SurroundedFlipped()
    {
        var iron = MakeChar<Ironclad>("IRONCLAD");
        var p1 = MakePlayer(1, 5, 80, 0, 3, iron, new List<CardModel>());
        var atk = new SingleAttackIntent(10);
        var backArm = MakeMonsterCreature(typeof(Crusher), "CRUSHER", 100, 100, 0, new AbstractIntent[] { atk });
        AddPower(backArm, MakePower<BackAttackLeftPower>(1, backArm));
        var cs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { backArm });

        double dmgBack = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(atk, p1, cs, backArm, false, true, false);
        double dmgFlipped = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(atk, p1, cs, backArm, false, true, true);
        Assert(Math.Abs(dmgBack - 15.0) < 1e-6 && Math.Abs(dmgFlipped - 10.0) < 1e-6,
            "B2-1c: BackAttackLeftPower gives 15 when facing away and 10 when ignoreBackAttack=true");

        var simNoFlip = new LearnedValueStore.SimCombatOverlay { SimActorBlock = 10, SimSurroundedFlipped = false };
        var simFlipped = new LearnedValueStore.SimCombatOverlay { SimActorBlock = 10, SimSurroundedFlipped = true };
        bool survNoFlip = CheckSurvival(cs, p1, simNoFlip);
        bool survFlipped = CheckSurvival(cs, p1, simFlipped);
        Assert(!survNoFlip && survFlipped,
            "B2-1d: SimSurroundedFlipped removes 1.5x back-attack incoming in DoesBeamNodeSurvive");

        // Dual-attack KaiserCrab: Crusher (back=10->15) + Rocket (front=12) both attack.
        // When flipped, Crusher becomes front (10) and Rocket becomes back (18) => total 28, NOT 22!
        var pDual = MakePlayer(1, 1, 80, 0, 3, iron, new List<CardModel>());
        var atkR = new SingleAttackIntent(12);
        var frontArm = MakeMonsterCreature(typeof(Rocket), "ROCKET", 100, 100, 0, new AbstractIntent[] { atkR });
        var csDual = MakeCombatState(new List<Player> { pDual }, new List<Creature> { backArm, frontArm });
        bool ignA, frcA, ignB, frcB;
        Act2HiveSemantics.ResolveSimBackAttackFlags(csDual, pDual, backArm, simFlipped, out ignA, out frcA);
        Act2HiveSemantics.ResolveSimBackAttackFlags(csDual, pDual, frontArm, simFlipped, out ignB, out frcB);
        double dCrusherFlipped = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(atk, pDual, csDual, backArm, false, true, ignA, frcA);
        double dRocketFlipped = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(atkR, pDual, csDual, frontArm, false, true, ignB, frcB);
        Assert(Math.Abs(dCrusherFlipped - 10.0) < 1e-6 && Math.Abs(dRocketFlipped - 18.0) < 1e-6,
            "B2-1d2: KaiserCrab dual-attack flip transfers 1.5x back-attack from Crusher (10) to Rocket (18)");

        // Beam state key & hash non-collision for Batch 2 SimCombatOverlay fields
        var mHash = typeof(NativeTacticalRlEngine).GetMethod("BuildBeamStateHash", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        var mRerankKey = typeof(NativeTacticalRlEngine).GetMethod("BuildCanonicalRerankStateKey", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        var nodeType = typeof(NativeTacticalRlEngine).GetNestedType("BeamNode", BindingFlags.Public | BindingFlags.NonPublic);
        var nArt1 = Activator.CreateInstance(nodeType);
        var sArt1 = new LearnedValueStore.SimCombatOverlay(); sArt1.SpendSimArtifact(backArm, 1);
        SetFieldOrProp(nArt1, "Sim", sArt1);
        var nArt2 = Activator.CreateInstance(nodeType);
        var sArt2 = new LearnedValueStore.SimCombatOverlay(); sArt2.SpendSimArtifact(backArm, 2);
        SetFieldOrProp(nArt2, "Sim", sArt2);
        long hArt1 = (long)mHash.Invoke(null, new object[] { csDual, pDual, nArt1 });
        long hArt2 = (long)mHash.Invoke(null, new object[] { csDual, pDual, nArt2 });
        string kArt1 = (string)mRerankKey.Invoke(null, new object[] { csDual, pDual, nArt1 });
        string kArt2 = (string)mRerankKey.Invoke(null, new object[] { csDual, pDual, nArt2 });
        Assert(hArt1 != hArt2 && kArt1 != kArt2,
            "B2-1d3: BuildBeamStateHash & BuildCanonicalRerankStateKey distinguish SimArtifactSpent 1 vs 2");

        var nW0 = Activator.CreateInstance(nodeType);
        SetFieldOrProp(nW0, "Sim", new LearnedValueStore.SimCombatOverlay { SimAddedWitherCount = 0, SimSurroundedFlipped = false });
        var nW1 = Activator.CreateInstance(nodeType);
        SetFieldOrProp(nW1, "Sim", new LearnedValueStore.SimCombatOverlay { SimAddedWitherCount = 1, SimSurroundedFlipped = true });
        long hW0 = (long)mHash.Invoke(null, new object[] { csDual, pDual, nW0 });
        long hW1 = (long)mHash.Invoke(null, new object[] { csDual, pDual, nW1 });
        string kW0 = (string)mRerankKey.Invoke(null, new object[] { csDual, pDual, nW0 });
        string kW1 = (string)mRerankKey.Invoke(null, new object[] { csDual, pDual, nW1 });
        Assert(hW0 != hW1 && kW0 != kW1,
            "B2-1d4: BuildBeamStateHash & BuildCanonicalRerankStateKey distinguish Wither/SurroundedFlipped");
    }

    static void TestB2_1_ArtifactCounter()
    {
        var iron = MakeChar<Ironclad>("IRONCLAD");
        var p1 = MakePlayer(1, 80, 80, 0, 5, iron, new List<CardModel>());
        var mecha = MakeMonsterCreature(typeof(MechaKnight), "MECHA_KNIGHT", 200, 200, 0, new AbstractIntent[0]);
        AddPower(mecha, MakePower<ArtifactPower>(3, mecha));
        var cs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { mecha });

        var bash = MakeCard(typeof(Bash), "BASH", CardType.Attack, TargetType.AnyEnemy, 2, 8, 0, null, p1);
        var sim0 = new LearnedValueStore.SimCombatOverlay { SimEnergy = 5 };
        var sim1 = Advance(cs, p1, sim0, bash, mecha, 0);
        var sim2 = Advance(cs, p1, sim1, bash, mecha, 0);
        var sim3 = Advance(cs, p1, sim2, bash, mecha, 0);
        var sim4 = Advance(cs, p1, sim3, bash, mecha, 0);

        Assert(sim1.GetSimArtifactSpent(mecha) == 1 && !sim1.SimAddedVulnerable.Contains(mecha),
            "B2-1e: Artifact=3 absorbs 1st debuff (spent=1, no Vuln)");
        Assert(sim3.GetSimArtifactSpent(mecha) == 3 && !sim3.SimAddedVulnerable.Contains(mecha),
            "B2-1f: Artifact=3 absorbs 2nd & 3rd debuffs (spent=3, no Vuln)");
        Assert(sim4.GetSimArtifactSpent(mecha) == 3 && sim4.SimAddedVulnerable.Contains(mecha),
            "B2-1g: 4th debuff lands in SimAddedVulnerable after 3 Artifact stacks spent");
    }

    static void TestB2_1_AeonglassWither()
    {
        var iron = MakeChar<Ironclad>("IRONCLAD");
        var p1 = MakePlayer(1, 80, 80, 0, 5, iron, new List<CardModel>());
        var aeon = MakeMonsterCreature(typeof(Aeonglass), "AEONGLASS", 200, 200, 0, new AbstractIntent[] { new SingleAttackIntent(10) });
        AddPower(aeon, MakePower<WitheringPresencePower>(1, aeon));
        var cs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { aeon });

        var defend = MakeCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, 1, 0, 5, null, p1);
        var sim5 = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimCardsPlayedThisTurn = 5, SimActorBlock = 10 };
        var sim6 = Advance(cs, p1, sim5, defend, null, 0);
        Assert(sim6.SimAddedWitherCount == 1,
            "B2-1h: Playing 6th card vs WitheringPresencePower sets SimAddedWitherCount == 1");

        var p1Low = MakePlayer(1, 1, 80, 0, 5, iron, new List<CardModel>());
        var csLow = MakeCombatState(new List<Player> { p1Low }, new List<Creature> { aeon });
        var simJustSurvive = new LearnedValueStore.SimCombatOverlay { SimActorBlock = 12, SimAddedWitherCount = 0 };
        var simWithWither = new LearnedValueStore.SimCombatOverlay { SimActorBlock = 12, SimAddedWitherCount = 1 };
        Assert(CheckSurvival(csLow, p1Low, simJustSurvive) && !CheckSurvival(csLow, p1Low, simWithWither),
            "B2-1i: SimAddedWitherCount=1 adds +3 blockable turn-end damage (10+3 > 12 block)");
    }

    static void TestB2_2_ImpaledHitCounterAndBrightenUp()
    {
        var fool = MakeChar<Fool>("FOOL");
        var p1 = MakePlayer(1, 60, 70, 0, 4, fool, new List<CardModel>());
        var enA = MakeMonsterCreature(typeof(TorchHeadAmalgam), "ENEMY_A", 120, 120, 0, new AbstractIntent[0]);
        var enB = MakeMonsterCreature(typeof(TorchHeadAmalgam), "ENEMY_B", 120, 120, 0, new AbstractIntent[0]);
        AddPower(enA, MakePower<ImpaledPower>(1, enA));
        var cs = MakeCombatState(new List<Player> { p1 }, new List<Creature> { enA, enB });

        var strike = MakeCard(typeof(StrikeIronclad), "STRIKE_FOOL", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, null, p1);
        var rhy = MakeCard(typeof(StrikeIronclad), "RHYTHM_STRIKE", CardType.Attack, TargetType.AnyEnemy, 1, 4, 0, null, p1);

        var sim0 = new LearnedValueStore.SimCombatOverlay { SimEnergy = 4, SimFoolActive = true, SimArrowsReady = 0, SimArrowsMax = 2, SimPlayedWahThisTurn = 1, SimPlayedChoThisTurn = 1 };
        var simHitB = Advance(cs, p1, sim0, strike, enB, 1);
        Assert(simHitB.SimArrowsReady == 0 && !simHitB.SimImpaledHitProgress.ContainsKey(enA),
            "B2-2a: Hitting non-Impaled enemy B does not advance Impaled enemy A HitCounter");

        // RhythmStrike with Wah+Cho played -> 3 hits on Impaled enemy A -> dislodges 1 arrow!
        var simHitA = Advance(cs, p1, sim0, rhy, enA, 1);
        Assert(simHitA.SimArrowsReady == 1,
            "B2-2b: 3-hit RhythmStrike on Impaled enemy A dislodges 1 arrow (SimArrowsReady +1)");

        var brighten = MakeCard(typeof(DefendIronclad), "BRIGHTEN_UP", CardType.Skill, TargetType.Self, 1, 0, 0, null, p1);
        var simBr = Advance(cs, p1, sim0, brighten, null, 1);
        Assert(simBr.SimSorrowInHand == 2 && simBr.SimJoyInHand == 2,
            "B2-2c: BrightenUp sets SimSorrowInHand += 2 and SimJoyInHand += 2");
    }

    static void TestB2_2_FoolPowersAndCards()
    {
        var fool = MakeChar<Fool>("FOOL");
        var iron = MakeChar<Ironclad>("IRONCLAD");
        var mateDef = MakeCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, 1, 0, 5, null, null);
        var p1 = MakePlayer(1, 60, 70, 0, 5, fool, new List<CardModel>());
        var p2 = MakePlayer(2, 60, 80, 0, 3, iron, new List<CardModel> { mateDef });
        var en = MakeMonsterCreature(typeof(TorchHeadAmalgam), "ENEMY", 200, 200, 0, new AbstractIntent[0]);
        var cs = MakeCombatState(new List<Player> { p1, p2 }, new List<Creature> { en });

        // AllIsWell + BrightenUp
        var aiw = MakeCard(typeof(DefendIronclad), "ALL_IS_WELL", CardType.Power, TargetType.Self, 1, 0, 0, null, p1, new DynamicVar("AllIsWellPower", 3m));
        var brighten = MakeCard(typeof(DefendIronclad), "BRIGHTEN_UP", CardType.Skill, TargetType.Self, 1, 0, 0, null, p1);
        var sim0 = new LearnedValueStore.SimCombatOverlay { SimEnergy = 5, SimFoolActive = true, SimArrowsReady = 1, SimArrowsMax = 2 };
        var simAiw = Advance(cs, p1, sim0, aiw, null, 1);
        var simAiwBr = Advance(cs, p1, simAiw, brighten, null, 1);
        Assert(simAiwBr.SimAllIsWellDelta == 3 && simAiwBr.SimActorBlock == 12,
            "B2-2d: AllIsWell(3) + BrightenUp(4 cards generated) grants 12 SimActorBlock");

        // ExplosiveArrows + Shoot
        var exp = MakeCard(typeof(DefendIronclad), "EXPLOSIVE_ARROWS", CardType.Power, TargetType.Self, 1, 0, 0, null, p1, new DynamicVar("ExplosiveArrowsPower", 8m));
        var shot = MakeCard(typeof(StrikeIronclad), "HEAVY_SHOT", CardType.Attack, TargetType.AnyEnemy, 1, 10, 0, null, p1);
        var simExp = Advance(cs, p1, sim0, exp, null, 1);
        var simExpShot = Advance(cs, p1, simExp, shot, en, 1);
        int extraOnEn = simExpShot.SimExtraDamage.ContainsKey(en) ? simExpShot.SimExtraDamage[en] : 0;
        Assert(extraOnEn >= 18,
            "B2-2e: ExplosiveArrows(8) + HeavyShot(10) adds +8 AoE bonus on impale");

        // SerratedArrows + SimAddedImpaled
        var ser = MakeCard(typeof(DefendIronclad), "SERRATED_ARROWS", CardType.Power, TargetType.Self, 1, 0, 0, null, p1, new DynamicVar("SerratedArrowsPower", 50m));
        var simSer = Advance(cs, p1, sim0, ser, null, 1);
        simSer.SimAddedImpaled.Add(en);
        double serDmg = LearnedValueStore.EstimateCardEffectiveDamage(shot, p1, en, 1, simSer, 3);
        Assert(serDmg >= 14.9,
            "B2-2f: SerratedArrows(50%) boosts HeavyShot(10) to 15 against SimAddedImpaled target");

        // Yah + LoosenArrow (dislodges arrow -> +1 Energy)
        var yah = MakeCard(typeof(DefendIronclad), "YAH", CardType.Power, TargetType.Self, 1, 0, 0, null, p1, new DynamicVar("YahPower", 1m));
        var wr = MakeCard(typeof(StrikeIronclad), "WREST", CardType.Attack, TargetType.AnyEnemy, 1, 5, 0, null, p1);
        var simYah = Advance(cs, p1, sim0, yah, null, 1);
        simYah.SimAddedImpaled.Add(en);
        int eBefore = simYah.SimEnergy;
        var simYahWr = Advance(cs, p1, simYah, wr, en, 1);
        Assert(simYahWr.SimEnergy == eBefore - 1 + 1,
            "B2-2g: Yah(1) + Wrest on Impaled target refunds +1 SimEnergy on arrow dislodge");

        // KiVerse + multi-tag WAH_CHO
        var kv = MakeCard(typeof(DefendIronclad), "KI_VERSE", CardType.Power, TargetType.Self, 1, 0, 0, null, p1, new DynamicVar("KiVersePower", 1m));
        var wahBlast = MakeCard(typeof(StrikeIronclad), "WAH_BLAST", CardType.Attack, TargetType.AnyEnemy, 1, 9, 0, null, p1);
        var simKv = Advance(cs, p1, sim0, kv, null, 1);
        var simKvWb = Advance(cs, p1, simKv, wahBlast, en, 1);
        int kvDmg = simKvWb.SimExtraDamage.ContainsKey(en) ? simKvWb.SimExtraDamage[en] : 0;
        Assert(simKv.SimKiVerseLeft == 1 && simKvWb.SimKiVerseLeft == 0 && kvDmg == 18,
            "B2-2h: KiVerse replays WahBlast (9*2=18) and decrements SimKiVerseLeft");

        // Motif & LostLute first-note trigger
        var motif = MakeCard(typeof(DefendIronclad), "MOTIF", CardType.Power, TargetType.Self, 1, 0, 0, null, p1, new DynamicVar("MotifPower", 1m));
        var lute = MakeCard(typeof(DefendIronclad), "LOST_LUTE", CardType.Power, TargetType.Self, 1, 0, 0, null, p1, new DynamicVar("LostLutePower", 1m));
        var simMl = Advance(cs, p1, sim0, motif, null, 1);
        simMl = Advance(cs, p1, simMl, lute, null, 1);
        var simMlNote1 = Advance(cs, p1, simMl, wahBlast, en, 1);
        int drawAfter1 = simMlNote1.SimCardDrawValue;
        var simMlNote2 = Advance(cs, p1, simMlNote1, wahBlast, en, 1);
        Assert(simMlNote1.SimMotifProccd && simMlNote1.SimLostLuteProccd && drawAfter1 == 8 && simMlNote2.SimCardDrawValue == 8,
            "B2-2i: Motif + LostLute trigger once on first note (+3 +5 = 8 SimCardDrawValue)");

        // Encore budget limit
        var enc = MakeCard(typeof(DefendIronclad), "ENCORE", CardType.Power, TargetType.Self, 1, 0, 0, null, p1, new DynamicVar("EncorePower", 2m));
        var simEnc = Advance(cs, p1, sim0, enc, null, 1);
        var simEnc1 = Advance(cs, p1, simEnc, wahBlast, en, 1);
        var simEnc2 = Advance(cs, p1, simEnc1, wahBlast, en, 1);
        Assert(simEnc.SimEncoreBudgetLeft == 2 && simEnc2.SimEncoreBudgetLeft == 0
            && !LearnedValueStore.CanPlayCardUnderPowers(p1.Creature, wahBlast, simEnc2),
            "B2-2j: Encore sets SimEncoreBudgetLeft=2 and CanPlayCardUnderPowers blocks at 0");

        // Yoga / Enrapture + LockedIn + WhistlingArrows + TunePower penalty
        var yoga = MakeCard(typeof(DefendIronclad), "YOGA", CardType.Skill, TargetType.AllAllies, 1, 0, 0, null, p1, new DynamicVar("StretchPower", 6m));
        var locked = MakeCard(typeof(DefendIronclad), "LOCKED_IN", CardType.Skill, TargetType.Self, 0, 0, 0, null, p1);
        var whistle = MakeCard(typeof(DefendIronclad), "WHISTLING_ARROWS", CardType.Skill, TargetType.Self, 0, 0, 0, null, p1);
        var simYoga = Advance(cs, p1, sim0, yoga, null, 1);
        var simLock = Advance(cs, p1, sim0, locked, null, 0);
        var simWhis = Advance(cs, p1, sim0, whistle, null, 0);
        Assert(simYoga.SimAllySupportValue > 10.0, "B2-2k: Yoga scores positive SimAllySupportValue for teammate Stretch");
        Assert(simLock.SimCardDrawValue >= 4 && simWhis.SimActorBlock >= 3, "B2-2l: LockedIn draw & WhistlingArrows block simulated");

        AddPower(p1.Creature, MakePower<TunePower>(1, p1.Creature));
        double termNoKi = EvalTerminal(cs, p1, new LearnedValueStore.SimCombatOverlay { SimPlayedKiThisTurn = 0 });
        double termWithKi = EvalTerminal(cs, p1, new LearnedValueStore.SimCombatOverlay { SimPlayedKiThisTurn = 1 });
        Assert(termWithKi > termNoKi + 5.0,
            "B2-2m: TunePower penalizes terminal score when SimPlayedKiThisTurn == 0");
    }

    static int RunAll()
    {
        InitReflection();
        TestB2_1_Plating();
        TestB2_1_SurroundedFlipped();
        TestB2_1_ArtifactCounter();
        TestB2_1_AeonglassWither();
        TestB2_2_ImpaledHitCounterAndBrightenUp();
        TestB2_2_FoolPowersAndCards();
        Console.WriteLine(string.Format("Summary: {0} passed, {1} failed", Passed, Failed));
        return Failed > 0 ? 1 : 0;
    }

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64",
                @"F:\dev\AiTeammate\mod"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        return RunAll();
    }
}
'''


def main() -> int:
    with tempfile.TemporaryDirectory() as tmp:
        cs_src = os.path.join(tmp, "TestRoute2B2.cs")
        cs_exe = os.path.join(tmp, "TestRoute2B2.exe")
        with open(cs_src, "w", encoding="utf-8") as fh:
            fh.write(CS_CODE)

        refs = [
            os.path.join(STS2_DIR, "mscorlib.dll"),
            os.path.join(STS2_DIR, "netstandard.dll"),
            os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
            os.path.join(STS2_DIR, "System.Runtime.dll"),
            os.path.join(STS2_DIR, "System.Collections.dll"),
            os.path.join(STS2_DIR, "System.Console.dll"),
            os.path.join(STS2_DIR, "System.Runtime.Serialization.Formatters.dll"),
            os.path.join(STS2_DIR, "sts2.dll"),
            MOD_DLL,
        ]
        cmd = [
            CSC, "/nostdlib", "/noconfig", "/target:exe", "/nowarn:1685,1701,1702",
            "/utf8output", "/codepage:65001", "/out:" + cs_exe,
        ] + ["/r:" + r for r in refs if os.path.exists(r)] + [cs_src]
        res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if res.returncode != 0:
            print(res.stdout)
            print(res.stderr)
            return res.returncode

        tmp_exe = os.path.join(STS2_DIR, "_tmp_test_route2_b2.exe")
        tmp_rc = os.path.join(STS2_DIR, "_tmp_test_route2_b2.runtimeconfig.json")
        try:
            shutil.copy2(cs_exe, tmp_exe)
            shutil.copy2(SRC_RC, tmp_rc)
            run = subprocess.run(["dotnet", tmp_exe], text=True, encoding="utf-8", errors="replace")
            return run.returncode
        finally:
            for p in (tmp_exe, tmp_rc):
                if os.path.exists(p):
                    try:
                        os.remove(p)
                    except Exception:
                        pass


if __name__ == "__main__":
    raise SystemExit(main())
