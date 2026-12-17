#!/usr/bin/env python3
"""Route 2 Batch 1 (B1-1 .. B1-5) Unit Test Suite.

Verifies every Batch 1 contract:
  B1-1: InfestedPrism (VitalSparkPower -> SimActorTaintedAdded only, not SimEnemyStrengthDelta) vs EnragePower
  B1-2: QueenBoss + TorchHeadAmalgam (SimQueenEnragedByAmalgam fires ONLY when Amalgam dies while Queen > 0)
  B1-3: TestSubjectBoss + AdaptablePower (safe cached reflection on isReviving, phase-kill cap & debuff clear)
  B1-4: Fool P0 (WAH_CHO_KI 3-note simultaneous tagging + Coda discount, CoveringFire single-mate block,
        TrackingPower ignores Impaled-only and boosts Weak only, QuietusPower & DislikeYouPower apply strictly to Shoot)
  B1-5: f[52] non-Fool ally block (Rally/Lift/DemonicShield/BeaconOfHope single-ledger + lethal-save rescue),
        f[53] dead-enemy debuff strip, (int)Math.Floor(dmg + 1e-6) + per-target AoE floor, clean lethal -24 exemption.
"""

from __future__ import annotations

import os
import shutil
import subprocess
import sys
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
using System.Runtime.CompilerServices;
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

public static class TestRoute2B1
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
        if (entry == "HEAVY_SHOT") dvList.Add(new DynamicVar("AimMultiplier", 2m));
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

    static MethodInfo _mAdvance;
    static MethodInfo _mFinalizeBoss;
    static MethodInfo _mExpand;

    static void InitEngineReflection()
    {
        var t = typeof(NativeTacticalRlEngine);
        _mAdvance = t.GetMethod("AdvanceSimStateWithUsed", BindingFlags.NonPublic | BindingFlags.Static);
        _mFinalizeBoss = t.GetMethod("FinalizeBossPhaseAndDeathTriggersInSim", BindingFlags.NonPublic | BindingFlags.Static);
        _mExpand = t.GetMethod("ExpandCandidates", BindingFlags.NonPublic | BindingFlags.Static);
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

    static LearnedValueStore.SimCombatOverlay CallAdvance(CombatState cs, Player actor, NativePlannedAction act, LearnedValueStore.SimCombatOverlay cur, HashSet<CardModel> used)
    {
        return (LearnedValueStore.SimCombatOverlay)_mAdvance.Invoke(null, new object[] { cs, actor, act, cur, used });
    }

    static void CallFinalizeBoss(CombatState cs, LearnedValueStore.SimCombatOverlay sim)
    {
        _mFinalizeBoss.Invoke(null, new object[] { cs, sim });
    }

    static List<NativePlannedAction> CallExpand(CombatState cs, Player actor, LearnedValueStore.SimCombatOverlay sim, HashSet<CardModel> used, HashSet<int> pots, int stepCount)
    {
        return (List<NativePlannedAction>)_mExpand.Invoke(null, new object[] { cs, actor, sim, used, pots, stepCount });
    }

    static void TestB1_1_InfestedPrism()
    {
        var p1 = MakePlayer(1UL, 70, 80, 0, 3, MakeChar<Ironclad>("IRONCLAD"), new List<CardModel>());
        var p2 = MakePlayer(2UL, 70, 80, 0, 3, MakeChar<Silent>("SILENT"), new List<CardModel>());
        var prism = MakeMonsterCreature(typeof(InfestedPrism), "INFESTED_PRISM", 60, 60, 0, new AbstractIntent[] { new MultiAttackIntent(6, 2) });
        AddPower(prism, MakePower<VitalSparkPower>(2, prism));
        var cs = MakeCombatState(new List<Player> { p1, p2 }, new List<Creature> { prism });

        var def = MakeCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, 1, 0, 5, new[] { CardTag.Defend }, p1);
        var stk = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, new[] { CardTag.Strike }, p1);
        var root = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };

        var simAfterSkill = CallAdvance(cs, p1, MakeCardAction(def, null), root, new HashSet<CardModel>());
        double actorIncAfterSkill = LearnedValueStore.ApplyCombatAttackIntentModifiers(12.0, 2, 0, false, false, false, false, 0, false, simAfterSkill.SimActorTaintedAdded);
        double mateIncAfterSkill = LearnedValueStore.ApplyCombatAttackIntentModifiers(12.0, 2, 0, false, false, false, false, 0, false, 0);
        Assert(simAfterSkill.SimActorTaintedAdded == 2
            && !simAfterSkill.SimEnemyStrengthDelta.ContainsKey(prism)
            && Math.Abs(actorIncAfterSkill - 16.0) < 0.01
            && Math.Abs(mateIncAfterSkill - 12.0) < 0.01,
            "B1-1: VitalSparkPower(2) + Skill adds SimActorTaintedAdded=2 (actor +4 on 2 hits, teammate +0), not SimEnemyStrengthDelta");

        var simAfterAtk = CallAdvance(cs, p1, MakeCardAction(stk, prism), root, new HashSet<CardModel>());
        Assert(simAfterAtk.SimActorTaintedAdded == 0,
            "B1-1: VitalSparkPower(2) + Attack leaves SimActorTaintedAdded=0");

        var enrageMob = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 60, 60, 0, new AbstractIntent[] { new SingleAttackIntent(10) });
        AddPower(enrageMob, MakePower<EnragePower>(2, enrageMob));
        var csEnr = MakeCombatState(new List<Player> { p1, p2 }, new List<Creature> { enrageMob });
        var simEnr = CallAdvance(csEnr, p1, MakeCardAction(def, null), root, new HashSet<CardModel>());
        int enrDelta = simEnr.SimEnemyStrengthDelta.ContainsKey(enrageMob) ? simEnr.SimEnemyStrengthDelta[enrageMob] : 0;
        Assert(enrDelta == 2 && simEnr.SimActorTaintedAdded == 0,
            "B1-1: EnragePower(2) + Skill still writes SimEnemyStrengthDelta=2 and keeps SimActorTaintedAdded=0");
    }

    static void TestB1_2_QueenAndAmalgam()
    {
        var p1 = MakePlayer(1UL, 70, 80, 0, 3, MakeChar<Ironclad>("IRONCLAD"), new List<CardModel>());
        var p2 = MakePlayer(2UL, 70, 80, 0, 3, MakeChar<Silent>("SILENT"), new List<CardModel>());
        var queen = MakeMonsterCreature(typeof(Queen), "QUEEN", 80, 80, 0, new AbstractIntent[] { new SingleAttackIntent(15) });
        var amalg = MakeMonsterCreature(typeof(TorchHeadAmalgam), "TORCH_HEAD_AMALGAM", 10, 40, 0, new AbstractIntent[] { new SingleAttackIntent(8) });
        var cs = MakeCombatState(new List<Player> { p1, p2 }, new List<Creature> { queen, amalg });
        var atk = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, 12, 0, new[] { CardTag.Strike }, p1);
        var root = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };

        var simKillAmalg = CallAdvance(cs, p1, MakeCardAction(atk, amalg), root, new HashSet<CardModel>());
        int queenStrOnAmalgKill = simKillAmalg.SimEnemyStrengthDelta.ContainsKey(queen) ? simKillAmalg.SimEnemyStrengthDelta[queen] : 0;
        Assert(simKillAmalg.SimQueenEnragedByAmalgam && queenStrOnAmalgKill == 2,
            "B1-2: Killing TorchHeadAmalgam while Queen alive activates SimQueenEnragedByAmalgam +2 Str on Queen");

        var nodeKillAmalg = new NativeTacticalRlEngine.BeamNode { Energy = 2, Sim = simKillAmalg, Steps = new List<NativePlannedAction> { MakeCardAction(atk, amalg) } };
        var simHitQueen = CallAdvance(cs, p1, MakeCardAction(atk, queen), root, new HashSet<CardModel>());
        var nodeHitQueen = new NativeTacticalRlEngine.BeamNode { Energy = 2, Sim = simHitQueen, Steps = new List<NativePlannedAction> { MakeCardAction(atk, queen) } };
        // With high incoming/alive Queen vs killing weak 8dmg Amalgam that triggers +2 Str on Queen
        double sKillAmalg = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p1, 3, nodeKillAmalg);
        Assert(simKillAmalg.SimQueenEnragedByAmalgam && !simHitQueen.SimQueenEnragedByAmalgam,
            "B1-2: Hitting Queen directly keeps SimQueenEnragedByAmalgam=false vs killing Amalgam (scoreKillAmalg=" + sKillAmalg.ToString("F1") + ")");

        // Contract 2 gate: Queen killed FIRST (HP=10), then Amalgam (HP=10)
        var queenLow = MakeMonsterCreature(typeof(Queen), "QUEEN", 10, 80, 0, new AbstractIntent[] { new SingleAttackIntent(15) });
        var amalgLow = MakeMonsterCreature(typeof(TorchHeadAmalgam), "TORCH_HEAD_AMALGAM", 10, 40, 0, new AbstractIntent[] { new SingleAttackIntent(8) });
        var cs2 = MakeCombatState(new List<Player> { p1, p2 }, new List<Creature> { queenLow, amalgLow });
        var simQFirst = CallAdvance(cs2, p1, MakeCardAction(atk, queenLow), root, new HashSet<CardModel>());
        var simQThenA = CallAdvance(cs2, p1, MakeCardAction(atk, amalgLow), simQFirst, new HashSet<CardModel>());
        int qStrAfterDead = simQThenA.SimEnemyStrengthDelta.ContainsKey(queenLow) ? simQThenA.SimEnemyStrengthDelta[queenLow] : 0;
        Assert(!simQThenA.SimQueenEnragedByAmalgam && qStrAfterDead == 0,
            "B1-2 Contract 2: Killing Queen first then Amalgam does NOT trigger SimQueenEnragedByAmalgam");
    }

    static void TestB1_3_TestSubject()
    {
        var p1 = MakePlayer(1UL, 70, 80, 0, 3, MakeChar<Ironclad>("IRONCLAD"), new List<CardModel>());
        var dummy = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 40, 40, 0, null);
        Assert(!LearnedValueStore.IsAdaptableReviving(null) && !LearnedValueStore.IsAdaptableReviving(dummy),
            "B1-3 Contract 3: IsAdaptableReviving safely returns false on null / non-TestSubject creature");

        var tsMonster = (TestSubject)FormatterServices.GetUninitializedObject(typeof(TestSubject));
        var ts = MakeCreature(15, 100, 0, CombatSide.Enemy);
        SetFieldOrProp(tsMonster, "<Id>k__BackingField", new ModelId("MONSTER", "TEST_SUBJECT"));
        SetFieldOrProp(tsMonster, "_id", new ModelId("MONSTER", "TEST_SUBJECT"));
        SetFieldOrProp(tsMonster, "_respawns", 0);
        SetFieldOrProp(tsMonster, "<Creature>k__BackingField", ts);
        SetFieldOrProp(tsMonster, "_creature", ts);
        SetFieldOrProp(ts, "<Monster>k__BackingField", tsMonster);
        SetFieldOrProp(ts, "_monster", tsMonster);

        var ad = MakePower<AdaptablePower>(1, ts);
        var dataType = typeof(AdaptablePower).GetNestedType("Data", BindingFlags.Public | BindingFlags.NonPublic);
        if (dataType != null)
        {
            object dataObj = FormatterServices.GetUninitializedObject(dataType);
            var isRevFld = dataType.GetField("isReviving", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (isRevFld != null) isRevFld.SetValue(dataObj, true);
            SetFieldOrProp(ad, "_internalData", dataObj);
        }
        AddPower(ts, ad);
        // Safe reflection with corrupt power too
        Assert(LearnedValueStore.IsAdaptableReviving(ts),
            "B1-3 Contract 3: IsAdaptableReviving reads AdaptablePower.Data.isReviving=true cleanly");

        var stk = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, 30, 0, new[] { CardTag.Strike }, p1);
        ((IList<CardModel>)p1.PlayerCombatState.Hand.Cards).Add(stk);
        var csRev = MakeCombatState(new List<Player> { p1 }, new List<Creature> { ts });
        var expRev = CallExpand(csRev, p1, new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 }, new HashSet<CardModel>(), new HashSet<int>(), 0);
        Assert(expRev.Count == 0,
            "B1-3: ExpandCandidates excludes TestSubject when AdaptablePower isReviving=true");

        // Now phase-alive TestSubject (respawns=0, hp=15), hit with 30 dmg + debuffs/poison
        if (dataType != null)
        {
            object dataObj = FormatterServices.GetUninitializedObject(dataType);
            var isRevFld = dataType.GetField("isReviving", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (isRevFld != null) isRevFld.SetValue(dataObj, false);
            SetFieldOrProp(ad, "_internalData", dataObj);
        }
        var bash = MakeCard(typeof(Bash), "BASH", CardType.Attack, TargetType.AnyEnemy, 2, 16, 0, null, p1, new DynamicVar("VulnerablePower", 2m));
        var root = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };
        var simKillPhase1 = CallAdvance(csRev, p1, MakeCardAction(stk, ts), root, new HashSet<CardModel>());
        // Simulate follow-up trying to add Poison/Vuln/Doom onto phase-dead TestSubject
        simKillPhase1.SimPoisonAdded[ts] = 10;
        simKillPhase1.SimAddedVulnerable.Add(ts);
        simKillPhase1.SimDoomAdded[ts] = 20;
        CallFinalizeBoss(csRev, simKillPhase1);

        int dmgCapped = simKillPhase1.SimExtraDamage.ContainsKey(ts) ? simKillPhase1.SimExtraDamage[ts] : -1;
        bool hasPoisonAfter = simKillPhase1.SimPoisonAdded.ContainsKey(ts);
        bool hasVulnAfter = simKillPhase1.SimAddedVulnerable.Contains(ts);
        bool hasDoomAfter = simKillPhase1.SimDoomAdded.ContainsKey(ts);
        bool debuffActive = LearnedValueStore.IsEnemyDebuffActiveAfterSim(csRev, ts, simKillPhase1);
        Assert(dmgCapped == 15 && !hasPoisonAfter && !hasVulnAfter && !hasDoomAfter && !debuffActive,
            "B1-3: Phase-1 kill caps SimExtraDamage at 15 and strips Poison/Vuln/Doom debuff rewards");
    }

    static void TestB1_4_FoolP0()
    {
        var fool = MakePlayer(1UL, 70, 80, 0, 4, MakeChar<Fool>("FOOL"), new List<CardModel>());
        var mate1 = MakePlayer(2UL, 70, 80, 0, 3, MakeChar<Ironclad>("IRONCLAD"), new List<CardModel>());
        var mate2 = MakePlayer(3UL, 70, 80, 0, 3, MakeChar<Silent>("SILENT"), new List<CardModel>());
        var mate3 = MakePlayer(4UL, 70, 80, 0, 3, MakeChar<Defect>("DEFECT"), new List<CardModel>());
        var e = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 80, 80, 0, new AbstractIntent[] { new SingleAttackIntent(10) });
        var cs4p = MakeCombatState(new List<Player> { fool, mate1, mate2, mate3 }, new List<Creature> { e });

        // 1) Multi-note WAH_CHO_KI + Lullaby + Coda discount
        var wahChoKi = MakeCard(typeof(WahChoKi), "WAH_CHO_KI", CardType.Skill, TargetType.Self, 1, 0, 0, new[] { CardTag.Wah, CardTag.Cho, CardTag.Ki }, fool);
        var tagsWck = FoolCardClassifier.Classify(wahChoKi);
        AddPower(fool.Creature, MakePower<LullabyPower>(6, fool.Creature));
        var coda = MakeCard(typeof(Coda), "CODA", CardType.Attack, TargetType.AnyEnemy, 3, 24, 0, null, fool);
        ((IList<CardModel>)fool.PlayerCombatState.Hand.Cards).Add(wahChoKi);
        ((IList<CardModel>)fool.PlayerCombatState.Hand.Cards).Add(coda);

        var simWck = CallAdvance(cs4p, fool, MakeCardAction(wahChoKi, null), new LearnedValueStore.SimCombatOverlay { SimEnergy = 1 }, new HashSet<CardModel>());
        var usedAfterWck = new HashSet<CardModel> { wahChoKi };
        var expAfterWck = CallExpand(cs4p, fool, simWck, usedAfterWck, new HashSet<int>(), 1);
        bool codaExpandableAtZeroEnergy = false;
        for (int i = 0; i < expAfterWck.Count; i++)
        {
            if (expAfterWck[i].CardModel == coda) { codaExpandableAtZeroEnergy = true; break; }
        }
        Assert(tagsWck.HasWah && tagsWck.HasCho && tagsWck.HasKi && tagsWck.NoteTagCount == 3
            && simWck.SimPlayedWahThisTurn == 1 && simWck.SimPlayedChoThisTurn == 1 && simWck.SimPlayedKiThisTurn == 1
            && simWck.SimMelodiesThisTurn == 3 && simWck.SimLullabyProccd && simWck.SimActorBlock == 6
            && codaExpandableAtZeroEnergy,
            "B1-4: WAH_CHO_KI sets HasWah&&HasCho&&HasKi, increments all 3 + SimMelodiesThisTurn=3, procs Lullaby(+6), reduces 3-cost Coda to 0");

        // 2) CoveringFire(8) with 3 teammates (4P): per-mate block == 8, NO self block, AllyMeanBlock == +8
        ((IList<PowerModel>)fool.Creature.Powers).Clear();
        AddPower(fool.Creature, MakePower<CoveringFirePower>(8, fool.Creature));
        int estCf = FoolSemantics5_196.EstimateCoveringFireTeamBlock(fool.Creature, true, null, FoolSemantics5_196.CountAliveTeammates(cs4p, fool));
        var heavyShot = MakeCard(typeof(HeavyShot), "HEAVY_SHOT", CardType.Attack, TargetType.AnyEnemy, 2, 20, 0, new[] { CardTag.Shoot }, fool);
        var simCf = CallAdvance(cs4p, fool, MakeCardAction(heavyShot, e), new LearnedValueStore.SimCombatOverlay { SimEnergy = 2 }, new HashSet<CardModel>());
        CombatCrossAttnReranker5_226.CoopTeamSnapshot cfSnap;
        CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(cs4p, fool, simCf, false, out cfSnap);
        Assert(estCf == 8 && simCf.SimTeamBlockGained == 8 && simCf.SimActorBlock == 0 && simCf.SimAllyAddedBlock.Count == 0
            && Math.Abs(cfSnap.AllyMeanBlock - 8.0f) < 0.01f,
            "B1-4 Contract 1: CoveringFire(8) in 4P gives SimTeamBlockGained=8 (not 24), SimActorBlock=0, AllyMeanBlock=8.0");

        // 3) TrackingPower(50): Impaled-only => 1.0x (6 dmg); Weak => 1.5x (9 dmg)
        ((IList<PowerModel>)fool.Creature.Powers).Clear();
        AddPower(fool.Creature, MakePower<TrackingPower>(50, fool.Creature));
        var strikeFool = MakeCard(typeof(StrikeFool), "STRIKE_FOOL", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, new[] { CardTag.Strike }, fool);
        var eImpOnly = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 60, 60, 0, null);
        AddPower(eImpOnly, MakePower<ImpaledPower>(2, eImpOnly));
        var eWeakOnly = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 60, 60, 0, null);
        AddPower(eWeakOnly, MakePower<WeakPower>(2, eWeakOnly));
        double dmgImp = LearnedValueStore.EstimateCardEffectiveDamage(strikeFool, fool, eImpOnly, 1, null, 1);
        double dmgWeak = LearnedValueStore.EstimateCardEffectiveDamage(strikeFool, fool, eWeakOnly, 1, null, 1);
        Assert(Math.Abs(dmgImp - 6.0) < 0.01 && Math.Abs(dmgWeak - 9.0) < 0.01,
            "B1-4: TrackingPower(50) leaves Impaled-only at 6 (1.0x) and boosts Weak target to 9 (1.5x)");

        // 4) QuietusPower(2) & DislikeYouPower(50): Shoot gets bonus, StrikeFool gets 0; Beam prefers Shoot with Quietus
        ((IList<PowerModel>)fool.Creature.Powers).Clear();
        AddPower(fool.Creature, MakePower<QuietusPower>(2, fool.Creature));
        AddPower(e, MakePower<DislikeYouPower>(50, e));
        double multShotQ = LearnedValueStore.EvaluatePowerDamageMultiplier(fool.Creature, e, heavyShot, null);
        double multStrikeQ = LearnedValueStore.EvaluatePowerDamageMultiplier(fool.Creature, e, strikeFool, null);
        Assert(multShotQ > 1.9 && Math.Abs(multStrikeQ - 1.0) < 0.01,
            "B1-4: QuietusPower(2)+DislikeYou(50) apply only to Shoot card (" + multShotQ.ToString("F2") + "x) and not StrikeFool (" + multStrikeQ.ToString("F2") + "x)");

        ((IList<PowerModel>)fool.Creature.Powers).Clear();
        ((IList<PowerModel>)e.Powers).Clear();
        var quietusCard = MakeCard(typeof(Quietus), "QUIETUS", CardType.Skill, TargetType.Self, 1, 0, 0, null, fool, new DynamicVar("QuietusPower", 2m));
        var simAfterQ = CallAdvance(cs4p, fool, MakeCardAction(quietusCard, null), new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 }, new HashSet<CardModel>());
        var csQuietBeam = MakeCombatState(new List<Player> { fool, mate1 }, new List<Creature> { MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 40, 40, 0, new AbstractIntent[] { new SingleAttackIntent(10) }) });
        var foolHandQ = new List<CardModel>();
        var qCardB = MakeCard(typeof(Quietus), "QUIETUS", CardType.Skill, TargetType.Self, 1, 0, 0, null, fool, new DynamicVar("QuietusPower", 2m));
        var sfCardB = MakeCard(typeof(StrikeFool), "STRIKE_FOOL", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, new[] { CardTag.Strike }, fool);
        var hsCardB = MakeCard(typeof(HeavyShot), "HEAVY_SHOT", CardType.Attack, TargetType.AnyEnemy, 2, 20, 0, new[] { CardTag.Shoot }, fool);
        foolHandQ.Add(sfCardB);
        foolHandQ.Add(qCardB);
        foolHandQ.Add(hsCardB);
        ((IList<CardModel>)fool.PlayerCombatState.Hand.Cards).Clear();
        foreach (var ch in foolHandQ) ((IList<CardModel>)fool.PlayerCombatState.Hand.Cards).Add(ch);
        SetFieldOrProp(fool.PlayerCombatState, "_energy", 3);
        SetFieldOrProp(fool.PlayerCombatState, "<Energy>k__BackingField", 3);
        var planQ = new NativeTacticalRlEngine().DecideLive(csQuietBeam, fool);
        bool beamPlaysQuietusThenShot = planQ.Count >= 2
            && planQ[0].Card != null && planQ[0].Card.Contains("QUIETUS")
            && planQ[1].Card != null && planQ[1].Card.Contains("HEAVY_SHOT");
        Assert(simAfterQ.SimQuietusAmount == 2 && !simAfterQ.SimQuietusUsed && beamPlaysQuietusThenShot,
            "B1-4: Playing QUIETUS sets SimQuietusAmount=2 and Beam plans QUIETUS -> HEAVY_SHOT (not StrikeFool)");
    }

    static void TestB1_5_CoopBlockDebuffFloorLethal()
    {
        // (a) f[52] non-Fool ally block single-ledger + lethal-save rescue
        var ic = MakePlayer(1UL, 70, 80, 0, 3, MakeChar<Ironclad>("IRONCLAD"), new List<CardModel>());
        var mateSave = MakePlayer(2UL, 10, 60, 0, 3, MakeChar<Silent>("SILENT"), new List<CardModel>());
        var enemyAtk18 = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 60, 60, 0, new AbstractIntent[] { new SingleAttackIntent(18) });
        var csSave = MakeCombatState(new List<Player> { ic, mateSave }, new List<Creature> { enemyAtk18 });
        var root3 = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };

        var rally = MakeCard(typeof(Rally), "RALLY", CardType.Skill, TargetType.AllAllies, 2, 0, 12, null, ic);
        var simRally = CallAdvance(csSave, ic, MakeCardAction(rally, null), root3, new HashSet<CardModel>());
        Assert(simRally.SimTeamBlockGained == 12 && simRally.SimActorBlock == 0 && simRally.SimAllyAddedBlock.Count == 0,
            "B1-5 Contract 1: Rally(12) writes only SimTeamBlockGained=12 (SimActorBlock=0, SimAllyAddedBlock empty)");

        var lift = MakeCard(typeof(Lift), "LIFT", CardType.Skill, TargetType.AnyAlly, 1, 0, 11, null, ic);
        var simLift = CallAdvance(csSave, ic, MakeCardAction(lift, mateSave.Creature), root3, new HashSet<CardModel>());
        int liftMateBlk = simLift.SimAllyAddedBlock.ContainsKey(mateSave.Creature) ? simLift.SimAllyAddedBlock[mateSave.Creature] : 0;
        Assert(liftMateBlk == 11 && simLift.SimTeamBlockGained == 0 && simLift.SimActorBlock == 0,
            "B1-5 Contract 1: Lift(11) writes only SimAllyAddedBlock[mate]=11 (SimTeamBlockGained=0, SimActorBlock=0)");

        AddPower(ic.Creature, MakePower<BeaconOfHopePower>(1, ic.Creature));
        var def8 = MakeCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, 1, 0, 8, new[] { CardTag.Defend }, ic);
        var simBeacon = CallAdvance(csSave, ic, MakeCardAction(def8, null), root3, new HashSet<CardModel>());
        Assert(simBeacon.SimActorBlock == 8 && simBeacon.SimTeamBlockGained == 4 && simBeacon.SimAllyAddedBlock.Count == 0,
            "B1-5 Contract 1: BeaconOfHope + Defend(8) writes SimActorBlock=8 and SimTeamBlockGained=4");
        ((IList<PowerModel>)ic.Creature.Powers).Clear();

        CombatCrossAttnReranker5_226.CoopTeamSnapshot snapBefore, snapAfter;
        CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(csSave, ic, root3, false, out snapBefore);
        CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(csSave, ic, simLift, false, out snapAfter);
        float[] f56Before = new float[56], f56After = new float[56];
        CombatNnueEvaluator5_193.ExtractFeatures(csSave, ic, root3, 3, 18.0, 0.0, false, false, f56Before);
        CombatNnueEvaluator5_193.ExtractFeatures(csSave, ic, simLift, 2, 18.0, 0.0, false, false, f56After);
        Assert(snapBefore.AllyLethalThreatAny && !snapAfter.AllyLethalThreatAny
            && Math.Abs(snapAfter.AllyMaxNetIncoming - 7.0) < 0.01
            && f56After[52] > f56Before[52] + 0.1f,
            "B1-5 f[52]: Lift(11) clears AllyLethalThreatAny (true->false), cuts AllyMaxNetIncoming 18->7, boosts NNUE f[52]");

        // Beam chooses Lift (rescuing mate from lethal) when energy=1 vs Strike(6) that fails to kill 60HP enemy
        var stk6 = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, 6, 0, new[] { CardTag.Strike }, ic);
        ((IList<CardModel>)ic.PlayerCombatState.Hand.Cards).Add(stk6);
        ((IList<CardModel>)ic.PlayerCombatState.Hand.Cards).Add(lift);
        SetFieldOrProp(ic.PlayerCombatState, "_energy", 1);
        SetFieldOrProp(ic.PlayerCombatState, "<Energy>k__BackingField", 1);
        var planSave = new NativeTacticalRlEngine().DecideLive(csSave, ic);
        Assert(planSave.Count >= 1 && planSave[0].Card != null && planSave[0].Card.Contains("LIFT"),
            "B1-5 f[52] Beam: Chooses Lift saving dying teammate over low-impact Strike");

        // (b) f[53] Dead enemy debuff strip (CrossAttn snap + NNUE f[53] + PostSim cand_f[38])
        var eDead = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 10, 40, 0, null);
        AddPower(eDead, MakePower<VulnerablePower>(2, eDead));
        var eClean = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 50, 50, 0, null);
        var csDeb = MakeCombatState(new List<Player> { ic, mateSave }, new List<Creature> { eDead, eClean });
        var simKillDeb = new LearnedValueStore.SimCombatOverlay();
        simKillDeb.SimExtraDamage[eDead] = 12;
        simKillDeb.SimAddedVulnerable.Add(eDead);

        CombatCrossAttnReranker5_226.CoopTeamSnapshot debSnap;
        CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(csDeb, ic, simKillDeb, false, out debSnap);
        float[] f56Deb = new float[56];
        CombatNnueEvaluator5_193.ExtractFeatures(csDeb, ic, simKillDeb, 2, 0.0, 12.0, false, false, f56Deb);
        var cfNode = new NativeTacticalRlEngine.BeamNode { Energy = 2, Sim = simKillDeb, Steps = new List<NativePlannedAction>() };
        float[] cand39 = new float[PostSimCandidateFeatures5_313.CandFeatureDim];
        PostSimCandidateFeatures5_313.PostSimCandidateSummary psSummary;
        PostSimCandidateFeatures5_313.ExtractCandidateFeatures(csDeb, ic, cfNode, cand39, out psSummary);
        Assert(debSnap.SharedDebuffBurstPotential == 0f && f56Deb[53] == 0f && cand39[28] == 0f && cand39[38] == 0f,
            "B1-5 f[53]: Killing Vulnerable enemy strips SharedDebuffBurstPotential=0, f[53]=0, PostSim added_vuln=0 & shared_debuff=0 while clean enemy alive");

        // (c) (int)Math.Floor(dmg + 1e-6) + per-target AoE floor
        var e14Vuln = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 14, 40, 0, null);
        AddPower(e14Vuln, MakePower<VulnerablePower>(2, e14Vuln));
        var e14Clean = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 14, 40, 0, null);
        var csFloor = MakeCombatState(new List<Player> { ic }, new List<Creature> { e14Vuln, e14Clean });
        var stk9 = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, 9, 0, new[] { CardTag.Strike }, ic);
        var simFloorSingle = CallAdvance(csFloor, ic, MakeCardAction(stk9, e14Vuln), new LearnedValueStore.SimCombatOverlay { SimEnergy = 1 }, new HashSet<CardModel>());
        int dmgFloor13 = simFloorSingle.SimExtraDamage.ContainsKey(e14Vuln) ? simFloorSingle.SimExtraDamage[e14Vuln] : -1;

        var aoe9 = MakeCard(typeof(WahSweep), "WAH_SWEEP", CardType.Attack, TargetType.AllEnemies, 1, 9, 0, null, ic);
        var simFloorAoe = CallAdvance(csFloor, ic, MakeCardAction(aoe9, null), new LearnedValueStore.SimCombatOverlay { SimEnergy = 1 }, new HashSet<CardModel>());
        int aoeVuln = simFloorAoe.SimExtraDamage.ContainsKey(e14Vuln) ? simFloorAoe.SimExtraDamage[e14Vuln] : -1;
        int aoeClean = simFloorAoe.SimExtraDamage.ContainsKey(e14Clean) ? simFloorAoe.SimExtraDamage[e14Clean] : -1;
        Assert(dmgFloor13 == 13 && aoeVuln == 13 && aoeClean == 9,
            "B1-5 Floor: 9 dmg vs 14HP Vulnerable floors to 13 (survives at 1HP); AoE independently floors to 13 and 9");

        // (d) 10HP clean lethal exempt from -24 order penalty
        double orderPenaltyWithoutKill = NativeTacticalRlEngine.EvaluateSequenceOrderAdjustment(false, true, false, false, true);
        double orderPenaltyCleanLethal = NativeTacticalRlEngine.EvaluateSequenceOrderAdjustment(false, true, false, false, false);
        var icLethal = MakePlayer(1UL, 70, 80, 0, 2, MakeChar<Ironclad>("IRONCLAD"), new List<CardModel>());
        var e10 = MakeMonsterCreature(typeof(Exoskeleton), "EXOSKELETON", 10, 40, 0, new AbstractIntent[] { new SingleAttackIntent(12) });
        var csLethal = MakeCombatState(new List<Player> { icLethal }, new List<Creature> { e10 });
        var stk12 = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, 12, 0, new[] { CardTag.Strike }, icLethal);
        var bash2 = MakeCard(typeof(Bash), "BASH", CardType.Attack, TargetType.AnyEnemy, 2, 8, 0, null, icLethal, new DynamicVar("VulnerablePower", 2m));
        ((IList<CardModel>)icLethal.PlayerCombatState.Hand.Cards).Add(bash2);
        ((IList<CardModel>)icLethal.PlayerCombatState.Hand.Cards).Add(stk12);
        var planLethal = new NativeTacticalRlEngine().DecideLive(csLethal, icLethal);
        Assert(Math.Abs(orderPenaltyWithoutKill - (-24.0)) < 0.01
            && Math.Abs(orderPenaltyCleanLethal - 0.0) < 0.01
            && planLethal.Count >= 1 && planLethal[0].Card != null && planLethal[0].Card.Contains("STRIKE_IRONCLAD"),
            "B1-5 Lethal Exemption: 10HP enemy with [Bash(8,2e), Strike(12,1e)] has 0.0 order penalty (vs -24.0) and Beam executes clean Strike lethal");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        // Warm up model singletons so cold JSON parsing does not consume depth-0 wall budget
        CombatNnueEvaluator5_193.Reload();
        CombatCrossAttnReranker5_226.Reload();
        InitEngineReflection();
        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };
        try
        {
            TestB1_1_InfestedPrism();
            TestB1_2_QueenAndAmalgam();
            TestB1_3_TestSubject();
            TestB1_4_FoolP0();
            TestB1_5_CoopBlockDebuffFloorLethal();
        }
        finally
        {
            NativeTacticalRlEngine.TestPlayableOverride = null;
        }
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
        cs_src = os.path.join(tmp, "TestRoute2B1.cs")
        cs_exe = os.path.join(tmp, "TestRoute2B1.exe")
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

        tmp_exe = os.path.join(STS2_DIR, "_tmp_test_route2_b1.exe")
        tmp_rc = os.path.join(STS2_DIR, "_tmp_test_route2_b1.runtimeconfig.json")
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
