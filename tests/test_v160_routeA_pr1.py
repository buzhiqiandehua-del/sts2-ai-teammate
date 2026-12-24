#!/usr/bin/env python3
"""Directive v1.6.0-routeA-pr1 offline verification suite.

Covers all 5 PR-A1 fixes:
1. GHOST_IN_A_JAR unblocked (PotionIsRevive only checks FAIRY; ActorHasEmergencySurvival
   only returns true for passive auto-revive potions, never active GHOST_IN_A_JAR / SMOKE).
2. 4P teammate rescue & Boss-room potion fixes:
   - BLOCK_POTION / SHIP_IN_A_BOTTLE / GHOST_IN_A_JAR / SPEED_POTION allow via TeamIncoming in MP
     while 1P stays gated on Incoming.
   - GIGANTIFICATION_POTION relaxes Damage >= 14 in 4P Boss room when a playable attack exists.
   - ScoreCombatPotionUse RequiresAttackingEnemy does not call IsEnemyAttacking(playerCreature).
   - Survival exemption (#5.169) supports 4P ally lethal rescue.
3. 4P Elite & IsBossApproach gates (PotionRoomPolicy5_190):
   - 4P Elite allows STRENGTH_POTION / DEXTERITY_POTION / VULNERABLE_POTION (1P stays Denied).
   - 4P Elite & IsBossApproach unlock on AnyAllyLethal and (TeamHpRatio < 0.40 && TeamUnblocked >= 30).
   - FAIRY_IN_A_BOTTLE / FOUL_POTION / meta-only remain Denied.
4. DECIMILLIPEDE_ELITE 4P scaling (Act2BossTactics5_200):
   - 4P (160 HP segment) allows high-Strength reset kill when otherMaxHpRatio <= 0.55.
   - 4P battered double segments (25+25 / 480) do not trigger highHpSurvivors penalty.
   - 1P (45 HP segment) legacy 6-arg overload stays bit-exact.
5. CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection recognizes REATTACH_POWER,
   ILLUSION_POWER, and ADAPTABLE_POWER.
"""

from __future__ import annotations

import hashlib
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
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

public static class TestV160RouteAPr1Runner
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
        Type t = typeof(TestV160RouteAPr1Runner).Assembly.GetType("RunnerBody");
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

    static T Uninit<T>() where T : class
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    static void SetMember(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            FieldInfo bf = t.GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (bf != null) { bf.SetValue(obj, val); return; }
            t = t.BaseType;
        }
    }

    static ModelId MakeModelId(string category, string entry)
    {
        return new ModelId(category, entry);
    }

    static PotionModel MakePotion<T>(string entry, Player owner) where T : PotionModel
    {
        T p;
        try { p = (T)Activator.CreateInstance(typeof(T), true); }
        catch { p = Uninit<T>(); }
        SetMember(p, "<Id>k__BackingField", MakeModelId("POTION", entry));
        SetMember(p, "Id", MakeModelId("POTION", entry));
        if (owner != null) SetMember(p, "_owner", owner);
        return p;
    }

    static PowerModel MakePower<T>(string entry, Creature owner, int amount) where T : PowerModel
    {
        T pw = Uninit<T>();
        SetMember(pw, "<Id>k__BackingField", MakeModelId("POWER", entry));
        SetMember(pw, "Id", MakeModelId("POWER", entry));
        SetMember(pw, "_amount", amount);
        SetMember(pw, "_owner", owner);
        return pw;
    }

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side)
    {
        Creature c = Uninit<Creature>();
        SetMember(c, "_currentHp", hp);
        SetMember(c, "_maxHp", maxHp);
        SetMember(c, "_block", block);
        SetMember(c, "<IsAlive>k__BackingField", hp > 0);
        SetMember(c, "Side", side);
        SetMember(c, "<Powers>k__BackingField", new List<PowerModel>());
        SetMember(c, "_powers", new List<PowerModel>());
        return c;
    }

    static void AddPower(Creature c, PowerModel pw)
    {
        List<PowerModel> list = null;
        FieldInfo f = typeof(Creature).GetField("_powers", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (f != null) list = f.GetValue(c) as List<PowerModel>;
        if (list == null)
        {
            list = new List<PowerModel>();
            SetMember(c, "_powers", list);
        }
        list.Add(pw);
        SetMember(c, "<Powers>k__BackingField", list);
    }

    static Player MakePlayer(ulong netId, int hp, int maxHp, int block, List<PotionModel> potions)
    {
        Player p = Uninit<Player>();
        Creature c = MakeCreature(hp, maxHp, block, CombatSide.Player);
        SetMember(p, "<NetId>k__BackingField", netId);
        SetMember(p, "NetId", netId);
        SetMember(p, "<Creature>k__BackingField", c);
        SetMember(p, "Creature", c);
        SetMember(c, "<Player>k__BackingField", p);
        List<PotionModel> slots = potions != null ? potions : new List<PotionModel>();
        SetMember(p, "_potionSlots", slots);
        SetMember(p, "<PotionSlots>k__BackingField", slots);
        return p;
    }

    static CombatState MakeCombat(List<Player> players, List<Creature> enemies)
    {
        CombatState cs = Uninit<CombatState>();
        List<Creature> allies = new List<Creature>();
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i] != null && players[i].Creature != null)
            {
                allies.Add(players[i].Creature);
                SetMember(players[i].Creature, "CombatState", cs);
                SetMember(players[i].Creature, "_combatState", cs);
                SetMember(players[i].Creature, "<CombatState>k__BackingField", cs);
            }
        }
        for (int i = 0; i < enemies.Count; i++)
        {
            if (enemies[i] != null)
            {
                SetMember(enemies[i], "CombatState", cs);
                SetMember(enemies[i], "_combatState", cs);
                SetMember(enemies[i], "<CombatState>k__BackingField", cs);
            }
        }
        SetMember(cs, "_players", players);
        SetMember(cs, "<Players>k__BackingField", players);
        SetMember(cs, "_allies", allies);
        SetMember(cs, "<Allies>k__BackingField", allies);
        SetMember(cs, "_enemies", enemies);
        SetMember(cs, "<Enemies>k__BackingField", enemies);
        SetMember(cs, "RoundNumber", 2);
        return cs;
    }

    static Creature MakeAttackingEnemy(int hp, int maxHp, int atkDmg)
    {
        Creature e = MakeCreature(hp, maxHp, 0, CombatSide.Enemy);
        MonsterModel mm = Uninit<DecimillipedeSegmentFront>();
        SetMember(mm, "<Id>k__BackingField", MakeModelId("MONSTER", "TEST_ENEMY"));
        SetMember(mm, "_creature", e);
        var ai = new SingleAttackIntent(atkDmg);
        var mv = new MoveState("TEST_ATK", null, new AbstractIntent[] { ai });
        SetMember(mm, "<NextMove>k__BackingField", mv);
        SetMember(mm, "NextMove", mv);
        SetMember(e, "<Monster>k__BackingField", mm);
        SetMember(e, "Monster", mm);
        return e;
    }

    public static int RunAll()
    {
        // ---- Mod 1: GHOST_IN_A_JAR unblocked & ActorHasEmergencySurvival ----
        List<PotionModel> ghostSlots = new List<PotionModel>();
        Player pGhost = MakePlayer(1UL, 40, 80, 0, ghostSlots);
        ghostSlots.Add(MakePotion<GhostInAJar>("GHOST_IN_A_JAR", pGhost));
        CombatState csDummy = MakeCombat(new List<Player> { pGhost }, new List<Creature>());
        Check(!NativeTacticalRlEngine.ActorHasEmergencySurvival(csDummy, pGhost),
            "Mod1: ActorHasEmergencySurvival returns false for active GHOST_IN_A_JAR");

        List<PotionModel> fairySlots = new List<PotionModel>();
        Player pFairy = MakePlayer(2UL, 40, 80, 0, fairySlots);
        fairySlots.Add(MakePotion<FairyInABottle>("FAIRY_IN_A_BOTTLE", pFairy));
        Check(NativeTacticalRlEngine.ActorHasEmergencySurvival(csDummy, pFairy),
            "Mod1: ActorHasEmergencySurvival stays true for passive FAIRY_IN_A_BOTTLE");

        // Ensure PotionRoomPolicy allows GHOST_IN_A_JAR when PotionIsRevive=false and PotionIsIntangible=true
        var ghostBoss = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Boss,
            PotionToken = "GHOST_IN_A_JAR",
            PotionIsIntangible = true,
            PotionIsRevive = false,
            PartySize = 4,
            ActorHp = 20,
            TotalIncoming = 50
        };
        Check(PotionRoomPolicy5_190.Allows(ghostBoss),
            "Mod1: GHOST_IN_A_JAR allowed in Boss room with PotionIsRevive=false");

        var ghostElite = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Elite,
            PotionToken = "GHOST_IN_A_JAR",
            PotionIsIntangible = true,
            PotionIsRevive = false,
            PartySize = 4,
            ActorHp = 20,
            TotalIncoming = 25
        };
        Check(PotionRoomPolicy5_190.Allows(ghostElite),
            "Mod1: GHOST_IN_A_JAR allowed in Elite room when preventing >= 8 damage");

        // ---- Mod 2: 4P teammate defense & Boss GIGANTIFICATION_POTION ----
        var blockSelfSafeAllyDanger4p = new PotionContext
        {
            PotionId = "BLOCK_POTION",
            IsMpCoopActive = true,
            PartySize = 4,
            Incoming = 0.0,
            TeamIncoming = 35.0,
            AnyAllyLethal = true,
            TargetIsAlly = true,
            IsBossOrElite = true
        };
        Check(!PotionTactics.Evaluate(blockSelfSafeAllyDanger4p).Veto,
            "Mod2: 4P BLOCK_POTION allowed when self Incoming==0 but TeamIncoming==35 & ally lethal");

        var shipSelfSafeAllyDanger4p = new PotionContext
        {
            PotionId = "SHIP_IN_A_BOTTLE",
            IsMpCoopActive = true,
            PartySize = 4,
            Incoming = 0.0,
            TeamIncoming = 28.0,
            AnyAllyLethal = true,
            TargetIsAlly = true,
            IsBossOrElite = true
        };
        Check(!PotionTactics.Evaluate(shipSelfSafeAllyDanger4p).Veto,
            "Mod2: 4P SHIP_IN_A_BOTTLE allowed when self Incoming==0 but TeamIncoming==28 & ally lethal");

        var ghostSelfSafeAllyDanger4p = new PotionContext
        {
            PotionId = "GHOST_IN_A_JAR",
            IsMpCoopActive = true,
            PartySize = 4,
            Incoming = 0.0,
            TeamIncoming = 40.0,
            AnyAllyLethal = true,
            TargetIsAlly = true,
            IsBossRoom = true,
            IsBossOrElite = true
        };
        Check(!PotionTactics.Evaluate(ghostSelfSafeAllyDanger4p).Veto,
            "Mod2: 4P GHOST_IN_A_JAR allowed when self Incoming==0 but TeamIncoming==40 & ally lethal");

        var speedSelfSafeAllyDanger4p = new PotionContext
        {
            PotionId = "SPEED_POTION",
            IsMpCoopActive = true,
            PartySize = 4,
            Incoming = 0.0,
            TeamIncoming = 30.0,
            AnyAllyLethal = true,
            IsBossRoom = true,
            IsBossOrElite = true
        };
        Check(!PotionTactics.Evaluate(speedSelfSafeAllyDanger4p).Veto,
            "Mod2: 4P SPEED_POTION allowed when self Incoming==0 but TeamIncoming==30 & ally lethal");

        var block1pNoIncoming = new PotionContext
        {
            PotionId = "BLOCK_POTION",
            IsMpCoopActive = false,
            PartySize = 1,
            Incoming = 0.0,
            TeamIncoming = 35.0
        };
        Check(PotionTactics.Evaluate(block1pNoIncoming).Veto,
            "Mod2: 1P BLOCK_POTION stays vetoed when Incoming==0");

        var gigBoss4pSmallAtk = new PotionContext
        {
            PotionId = "GIGANTIFICATION_POTION",
            IsMpCoopActive = true,
            PartySize = 4,
            IsBossRoom = true,
            IsBossOrElite = true,
            Energy = 3
        };
        gigBoss4pSmallAtk.Hand.Add(new PotionHandCard { IsAttack = true, IsPlayable = true, Cost = 1, Damage = 8 });
        Check(!PotionTactics.Evaluate(gigBoss4pSmallAtk).Veto,
            "Mod2: 4P Boss GIGANTIFICATION_POTION allowed with playable 8-dmg attack");

        var gigBoss4pNoAtk = new PotionContext
        {
            PotionId = "GIGANTIFICATION_POTION",
            IsMpCoopActive = true,
            PartySize = 4,
            IsBossRoom = true,
            IsBossOrElite = true,
            Energy = 3
        };
        gigBoss4pNoAtk.Hand.Add(new PotionHandCard { IsAttack = false, IsBlock = true, IsPlayable = true, Cost = 1, Block = 5 });
        Check(PotionTactics.Evaluate(gigBoss4pNoAtk).Veto,
            "Mod2: 4P Boss GIGANTIFICATION_POTION still vetoed with 0 playable attacks");

        var gigNonBoss4pSmallAtk = new PotionContext
        {
            PotionId = "GIGANTIFICATION_POTION",
            IsMpCoopActive = true,
            PartySize = 4,
            IsBossRoom = false,
            IsBossOrElite = true,
            Energy = 3
        };
        gigNonBoss4pSmallAtk.Hand.Add(new PotionHandCard { IsAttack = true, IsPlayable = true, Cost = 1, Damage = 8 });
        Check(PotionTactics.Evaluate(gigNonBoss4pSmallAtk).Veto,
            "Mod2: 4P non-Boss GIGANTIFICATION_POTION keeps Damage>=14 guard");

        // Verify ComputeTeamVitalityForPotion detects threatened ally
        Player selfSafe = MakePlayer(1UL, 70, 80, 30, null);
        Player allyDanger = MakePlayer(2UL, 18, 70, 0, null);
        Creature enemyAtk = MakeAttackingEnemy(100, 100, 22);
        CombatState csVital = MakeCombat(new List<Player> { selfSafe, allyDanger }, new List<Creature> { enemyAtk });
        bool anyAllyLethal;
        double teamHpRatio;
        double teamUnblocked;
        LearnedValueStore.ComputeTeamVitalityForPotion(csVital, selfSafe, null, out anyAllyLethal, out teamHpRatio, out teamUnblocked);
        Check(anyAllyLethal && teamUnblocked >= 20.0 && teamHpRatio < 0.65,
            "Mod2: ComputeTeamVitalityForPotion flags AnyAllyLethal (unblocked=" + teamUnblocked.ToString("F1") + ", ratio=" + teamHpRatio.ToString("F2") + ")");

        // ---- Mod 3: 4P Elite combat potions & IsBossApproach unlock ----
        string[] elitePots = new string[] { "STRENGTH_POTION", "DEXTERITY_POTION", "VULNERABLE_POTION", "FOCUS_POTION", "ENERGY_POTION", "SHACKLING_POTION" };
        for (int i = 0; i < elitePots.Length; i++)
        {
            var g4p = new PotionGateInput5_190
            {
                Room = PotionRoomKind5_190.Elite,
                PartySize = 4,
                PotionToken = elitePots[i],
                ActorHp = 70,
                ActorMaxHp = 80,
                TotalIncoming = 10
            };
            Check(PotionRoomPolicy5_190.Allows(g4p),
                "Mod3: 4P Elite allows " + elitePots[i]);

            var g1p = new PotionGateInput5_190
            {
                Room = PotionRoomKind5_190.Elite,
                PartySize = 1,
                PotionToken = elitePots[i],
                ActorHp = 70,
                ActorMaxHp = 80,
                TotalIncoming = 10
            };
            Check(!PotionRoomPolicy5_190.Allows(g1p),
                "Mod3: 1P Elite preserves Denied for " + elitePots[i]);
        }

        // Retained/meta potions stay denied even in 4P Elite
        var fairyElite4p = new PotionGateInput5_190 { Room = PotionRoomKind5_190.Elite, PartySize = 4, PotionToken = "FAIRY_IN_A_BOTTLE", PotionIsRevive = true };
        var foulElite4p = new PotionGateInput5_190 { Room = PotionRoomKind5_190.Elite, PartySize = 4, PotionToken = "FOUL_POTION", PotionIsMetaOnly = true };
        Check(!PotionRoomPolicy5_190.Allows(fairyElite4p) && !PotionRoomPolicy5_190.Allows(foulElite4p),
            "Mod3: 4P Elite keeps FAIRY_IN_A_BOTTLE & FOUL_POTION denied");

        // 4P Elite ally lethal unlocks InstantBlock/Damage potions even when self is safe
        var eliteAllyLethalBlock = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Elite,
            PartySize = 4,
            PotionToken = "BLOCK_POTION",
            ActorHp = 75,
            ActorMaxHp = 80,
            TotalIncoming = 0,
            AnyAllyLethal = true,
            PotionBlock = 12
        };
        Check(PotionRoomPolicy5_190.Allows(eliteAllyLethalBlock),
            "Mod3: 4P Elite allows BLOCK_POTION when AnyAllyLethal==true");

        // IsBossApproach unlocks on AnyAllyLethal or (TeamHpRatio < 0.40 && TeamUnblocked >= 30) in 4P, NOT in 1P
        var baAllyLethal4p = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Normal,
            PartySize = 4,
            IsBossApproach = true,
            ActorHp = 70,
            TotalIncoming = 0,
            EmptyPotionSlots = 2,
            AnyAllyLethal = true,
            PotionBlock = 12
        };
        Check(PotionRoomPolicy5_190.Allows(baAllyLethal4p),
            "Mod3: 4P IsBossApproach unlocks on AnyAllyLethal");

        var baLowTeam4p = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Normal,
            PartySize = 4,
            IsBossApproach = true,
            ActorHp = 35,
            TotalIncoming = 10,
            EmptyPotionSlots = 2,
            TeamHpRatio = 0.35,
            TeamUnblocked = 35.0,
            PotionBlock = 12
        };
        Check(PotionRoomPolicy5_190.Allows(baLowTeam4p),
            "Mod3: 4P IsBossApproach unlocks on TeamHpRatio<0.40 && TeamUnblocked>=30");

        var baLowTeam1p = new PotionGateInput5_190
        {
            Room = PotionRoomKind5_190.Normal,
            PartySize = 1,
            IsBossApproach = true,
            ActorHp = 35,
            TotalIncoming = 10,
            EmptyPotionSlots = 2,
            TeamHpRatio = 0.35,
            TeamUnblocked = 35.0,
            PotionBlock = 12
        };
        Check(!PotionRoomPolicy5_190.Allows(baLowTeam1p),
            "Mod3: 1P IsBossApproach stays locked");

        // ---- Mod 4: DECIMILLIPEDE_ELITE 4P scaling ----
        // 4P 160 HP segment, Strength=4, other segments at 50% HP -> allowed kill reset (+58.0)
        double dec4pStrKill = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            30, 160, 80, 0.50, 4, false, true, false, 4);
        Check(dec4pStrKill >= 55.0,
            "Mod4: 4P Decimillipede (160 HP) high-Str kill resets when otherMaxHpRatio=0.50 (got " + dec4pStrKill.ToString("F1") + ")");

        // 4P 160 HP segment, Strength=4, other segments at 80% HP -> still penalized (-120)
        double dec4pStrHold = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            30, 160, 128, 0.80, 4, false, true, false, 4);
        Check(dec4pStrHold <= -100.0,
            "Mod4: 4P Decimillipede (160 HP) high-Str isolated kill blocked when otherMaxHpRatio=0.80 (got " + dec4pStrHold.ToString("F1") + ")");

        // 4P 12% trim tolerance: maxAliveHp=160 -> tol=19 -> targetHp=145 still gets +14 trim bonus
        double dec4pTrim = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(
            145, 160, 160, 0.90, 0, false, false, false, 4);
        Check(Math.Abs(dec4pTrim - 14.0) < 1e-6,
            "Mod4: 4P Decimillipede 12% trim tolerance grants +14 for 145 vs 160 (got " + dec4pTrim.ToString("F1") + ")");

        // 4P battered double segments (25 + 25 HP out of 3*160=480): highHpSurvivors must be FALSE
        Check(!Act2BossTactics5_200.AreReattachSurvivorsHighHpPure(25.0 / 160.0, 50, 480, 4),
            "Mod4: 4P battered 25+25/480 HP segments do NOT trigger highHpSurvivors");
        // 1P legacy (sum=50 > 45 with totalMaxHp=135): highHpSurvivors stays TRUE
        Check(Act2BossTactics5_200.AreReattachSurvivorsHighHpPure(25.0 / 90.0, 50, 135, 1),
            "Mod4: 1P legacy sum=50>45 keeps highHpSurvivors==true");

        // 1P legacy 6-arg overload stays exact (45 HP segment)
        double dec1pTrim = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(45, 45, 0, false, false, false);
        double dec1pVia9 = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(45, 45, 45, 0.9, 0, false, false, false, 1);
        double dec1pStrVia9 = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(20, 45, 45, 0.50, 4, false, true, false, 1);
        double dec1pStr6 = Act2BossTactics5_200.EvaluateDecimillipedeTargetPure(20, 45, 4, false, true, false);
        Check(Math.Abs(dec1pTrim - dec1pVia9) < 1e-9 && Math.Abs(dec1pStr6 - dec1pStrVia9) < 1e-9,
            "Mod4: 1P (45 HP) 9-arg overload matches legacy 6-arg overload exactly");

        // ---- Mod 5: HasReviveOrMultiPhaseProtection ----
        Creature cReattach = MakeCreature(120, 120, 0, CombatSide.Enemy);
        AddPower(cReattach, MakePower<ReattachPower>("REATTACH_POWER", cReattach, 60));
        Check(CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(cReattach),
            "Mod5: HasReviveOrMultiPhaseProtection detects REATTACH_POWER");

        Creature cIllusion = MakeCreature(20, 20, 0, CombatSide.Enemy);
        AddPower(cIllusion, MakePower<IllusionPower>("ILLUSION_POWER", cIllusion, 1));
        Check(CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(cIllusion),
            "Mod5: HasReviveOrMultiPhaseProtection detects ILLUSION_POWER");

        Creature cAdapt = MakeCreature(100, 100, 0, CombatSide.Enemy);
        AddPower(cAdapt, MakePower<AdaptablePower>("ADAPTABLE_POWER", cAdapt, 1));
        Check(CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(cAdapt),
            "Mod5: HasReviveOrMultiPhaseProtection detects ADAPTABLE_POWER");

        Creature cPlain = MakeCreature(80, 80, 0, CombatSide.Enemy);
        AddPower(cPlain, MakePower<StrengthPower>("STRENGTH_POWER", cPlain, 3));
        Check(!CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(cPlain),
            "Mod5: HasReviveOrMultiPhaseProtection returns false for plain StrengthPower enemy");

        Console.WriteLine("C#_SUMMARY: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    for p in (REPO_DLL, SCRATCH_DLL, GAME_DLL):
        check(p.exists(), f"DLL exists: {p}")
    h_repo = sha256_file(REPO_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    h_game = sha256_file(GAME_DLL)
    check(h_repo == h_scratch == h_game, f"3-DLL SHA-256 match ({h_repo[:16]}...)")

    with tempfile.TemporaryDirectory(prefix="test_v160_routeA_pr1_") as tmp_str:
        tmp = Path(tmp_str)
        cs_path = tmp / "TestV160RouteAPr1Runner.cs"
        exe_path = tmp / "TestV160RouteAPr1Runner.exe"
        rc_path = tmp / "TestV160RouteAPr1Runner.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll",
            "System.Linq.dll", "System.IO.dll", "System.IO.FileSystem.dll",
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

        cres = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        check(cres.returncode == 0, "C# TestV160RouteAPr1Runner compiled cleanly")
        if cres.returncode != 0:
            print(cres.stdout)
            print(cres.stderr)
            return 1

        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [str(STS2_DIR)],
            }
        }), encoding="utf-8")

        rres = subprocess.run(
            [DOTNET, "exec", str(exe_path), str(REPO / "mod"), str(STS2_DIR)],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
        )
        print(rres.stdout.rstrip())
        if rres.stderr.strip():
            print(rres.stderr.rstrip())
        check(rres.returncode == 0, f"C# PR-A1 unit assertions passed (rc={rres.returncode})")

    print(f"SUMMARY: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
