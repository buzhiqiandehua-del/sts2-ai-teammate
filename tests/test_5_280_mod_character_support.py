#!/usr/bin/env python3
"""Directive v1.2.0-M1 verification suite (test_5_280_mod_character_support):
1. Static source-contract & C# 5 safety checks:
   - LocalDuoHost defines GetAllPlayableCharacters(bool) & GetAllPlayableCharactersFromSource(...),
     aligning with sts2.dll ModelDb.AllCharacters + CharacterModel.IsPlayable + StartingDeck != null.
   - CycleBotCharacter uses GetAllPlayableCharacters(true) (not locked to OfficialPlayableCharacterIds).
   - RandomizeDuoCharacters supports all playable Mod characters + AITEAMMATE_RANDOM_VANILLA_ONLY=1 fallback
     + AITEAMMATE_P2_CHAR=<ModCharId> pinning.
   - GetBotCharacterButtonLabel reads localized Title with C# 5 null/try-catch + [MOD] badge.
   - AlphaDefectSessionManager.IsSupportedCharacter returns false for third-party Mod characters.
   - DeckSynergyEvaluator.ResolveActorCharacterClass returns normalized uppercase Entry without vanilla fallback.
   - CombatCrossAttnReranker5_226, CombatNnueEvaluator5_193, DeckDeepSetsEvaluator5_195, CrossAttnDraftEvaluator5_208,
     and DualCombatEnv safely handle unknown Mod characters; frozen assets & feature scaling untouched; C# 5 safe.
2. Offline C# Runtime Unit Tests (Test5280Runner):
   - Synthetic 3rd-party Mod CharacterModels (MOD_CHRONOMANCER, MOD_ASTRAL_MAGE, plus IsPlayable=false & StartingDeck=null stubs)
     + vanilla 6 playable + 4 non-playable sts2.dll stubs: verifies filtering & sorting (official 6 first incl. FOOL,
     Mod chars appended in Entry order, non-playable/invalid excluded).
   - Verifies cycling, AITEAMMATE_P2_CHAR / ResolvePinnedCharacter, [MOD] button label (even if LocString throws).
   - Verifies AlphaDefectMacroEngine.IsActiveForPlayer == false, ResolveActorCharacterClass == MOD_CHRONOMANCER (and
     MOD_SILENT_ECHO never collapses to SILENT).
   - Verifies CombatNnueEvaluator5_193, CombatCrossAttnReranker5_226, DeckDeepSetsEvaluator5_195, CrossAttnDraftEvaluator5_208
     return neutral 0.0 (no NaN/Inf/OOB/exception) for Mod characters even when weights are loaded, while Ironclad still works.
   - Verifies full E2E pipeline for Mod character: CardReward 3-pick-1 -> Relic Choice -> Campfire (Smith & Heal) ->
     Combat DecideLiveDetailed (including custom Mod DynamicVars & DynamicVars==null cards, restoring LocalContext.NetId).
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
GAME_MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core")
GAME_DLL = GAME_MOD_DIR / "AiTeammate.dll"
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
using Godot;
using AiTeammate;
using AiTeammate.AlphaDefect;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Characters;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

// Synthetic 3rd-party Mod classes living inside Test5280Runner assembly (!= sts2.dll)
public class ModChronomancerChar : CharacterModel
{
    private readonly List<CardModel> _deck = new List<CardModel>();
    private readonly bool _playable;
    private readonly bool _nullDeck;
    public ModChronomancerChar() : this(true, false) { }
    public ModChronomancerChar(bool playable, bool nullDeck) { _playable = playable; _nullDeck = nullDeck; }
    public override bool IsPlayable { get { return _playable; } }
    public override Color NameColor { get { return Colors.Cyan; } }
    public override CharacterGender Gender { get { return CharacterGender.Neutral; } }
    protected override CharacterModel UnlocksAfterRunAs { get { return null; } }
    public override int StartingHp { get { return 72; } }
    public override int StartingGold { get { return 99; } }
    public override CardPoolModel CardPool { get { return null; } }
    public override RelicPoolModel RelicPool { get { return null; } }
    public override PotionPoolModel PotionPool { get { return null; } }
    public override IEnumerable<CardModel> StartingDeck { get { return _nullDeck ? null : (IEnumerable<CardModel>)_deck; } }
    public override IReadOnlyList<RelicModel> StartingRelics { get { return new RelicModel[0]; } }
    public override float AttackAnimDelay { get { return 0.1f; } }
    public override float CastAnimDelay { get { return 0.1f; } }
    public override List<string> GetArchitectAttackVfx() { return new List<string>(); }
}

public class ModChronoCard : CardModel
{
    public ModChronoCard() : base(1, CardType.Attack, CardRarity.Common, TargetType.AnyEnemy) { }
    public new string Title { get; set; }
    public new string Description { get; set; }
}

public class ModChronoRelic : RelicModel
{
    public override RelicRarity Rarity { get { return RelicRarity.Common; } }
    public new string Title { get; set; }
    public string Description { get; set; }
}

internal static class Test5280Entry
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
        Type runner = typeof(Test5280Entry).Assembly.GetType("Test5280Runner");
        MethodInfo runMi = runner.GetMethod("RunAll", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (int)runMi.Invoke(null, new object[] { args });
    }
}

internal static class Test5280Runner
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

    private static CharacterModel MakeVanillaCharStub(Type charType, string entry)
    {
        var ch = (CharacterModel)FormatterServices.GetUninitializedObject(charType);
        SetFieldOrProp(ch, "<Id>k__BackingField", new ModelId("CHARACTER", entry));
        return ch;
    }

    private static CharacterModel MakeModChar(string entry, bool playable, bool nullDeck)
    {
        var ch = new ModChronomancerChar(playable, nullDeck);
        SetFieldOrProp(ch, "<Id>k__BackingField", new ModelId("CHARACTER", entry));
        return ch;
    }

    private static ModChronoCard MakeModCard(string entry, string title, string desc, CardType ct, TargetType tt, int cost, int dmg, int blk, int draw, int weak, Player owner, bool includeCustomVar, bool nullDynVars)
    {
        var card = (ModChronoCard)FormatterServices.GetUninitializedObject(typeof(ModChronoCard));
        card.Title = title;
        card.Description = desc;
        SetFieldOrProp(card, "<Id>k__BackingField", new ModelId("CARD", entry));
        SetFieldOrProp(card, "<IsMutable>k__BackingField", true);
        SetFieldOrProp(card, "<Type>k__BackingField", ct);
        SetFieldOrProp(card, "_type", ct);
        SetFieldOrProp(card, "<TargetType>k__BackingField", tt);
        SetFieldOrProp(card, "_targetType", tt);
        SetFieldOrProp(card, "<Owner>k__BackingField", owner);
        SetFieldOrProp(card, "_owner", owner);
        SetFieldOrProp(card, "_exhaustOnPlay", false);

        if (!nullDynVars)
        {
            var dvList = new List<DynamicVar>();
            if (dmg > 0) dvList.Add(new DamageVar(dmg, ValueProp.Move));
            if (blk > 0) dvList.Add(new BlockVar(blk, ValueProp.Move));
            if (draw > 0) dvList.Add(new DynamicVar("Cards", draw));
            if (weak > 0) dvList.Add(new DynamicVar("WeakPower", weak));
            if (includeCustomVar) dvList.Add(new DynamicVar("ChronoCharge", 3));
            var dyn = new DynamicVarSet(dvList.ToArray());
            SetFieldOrProp(card, "_dynamicVars", dyn);
            SetFieldOrProp(card, "<DynamicVars>k__BackingField", dyn);
        }

        if (cost >= 0)
        {
            var energyCost = new CardEnergyCost(card, cost, false);
            SetFieldOrProp(card, "_energyCost", energyCost);
            SetFieldOrProp(card, "<EnergyCost>k__BackingField", energyCost);
        }
        return card;
    }

    private static ModChronoRelic MakeModRelic(string entry, string title, string desc)
    {
        var r = (ModChronoRelic)FormatterServices.GetUninitializedObject(typeof(ModChronoRelic));
        r.Title = title;
        r.Description = desc;
        SetFieldOrProp(r, "<Id>k__BackingField", new ModelId("RELIC", entry));
        SetFieldOrProp(r, "<IsMutable>k__BackingField", true);
        return r;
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

    private static Player MakePlayer(ulong netId, CharacterModel ch, int hp, int maxHp, int energy, List<CardModel> handCards, List<CardModel> deckCards)
    {
        var c = MakeCreature(hp, maxHp, 0, CombatSide.Player);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Character>k__BackingField", ch);
        SetFieldOrProp(p, "_character", ch);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        SetFieldOrProp(p, "<IsActiveForHooks>k__BackingField", true);

        var deck = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(deck, "_cards", deckCards ?? new List<CardModel>());
        SetFieldOrProp(deck, "<Cards>k__BackingField", deckCards ?? new List<CardModel>());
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

    private static Creature MakeAttackingEnemy(int hp, int attackDmg)
    {
        var enemy = MakeCreature(hp, hp, 0, CombatSide.Enemy);
        Type concreteMonster = null;
        foreach (Type t in typeof(MonsterModel).Assembly.GetTypes())
        {
            if (t.IsSubclassOf(typeof(MonsterModel)) && !t.IsAbstract)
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
        return enemy;
    }

    private static CombatState MakeCombatState(List<Player> players, List<Creature> enemies, out RunState rs)
    {
        rs = (RunState)FormatterServices.GetUninitializedObject(typeof(RunState));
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

    public static int RunAll(string[] args)
    {
        string gameModDir = (args != null && args.Length > 0) ? args[0] : "";
        string tmpLedger = Path.Combine(Path.GetTempPath(), "test_5280_ledger_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
        ModAdaptiveLedger.ExplicitLedgerPathForTests = tmpLedger;

        try
        {
            // Load real NNUE / CrossAttn weights if present to verify unknown-character neutrality under active models
            if (!string.IsNullOrEmpty(gameModDir))
            {
                string nnuePath = Path.Combine(gameModDir, "nnue_value_weights.json");
                if (File.Exists(nnuePath)) CombatNnueEvaluator5_193.LoadFromPath(nnuePath, true);
                string caPath = Path.Combine(gameModDir, "combat_cross_attn_weights.json");
                if (File.Exists(caPath))
                {
                    System.Environment.SetEnvironmentVariable("AITEAMMATE_COMBAT_CROSS_ATTN_PATH", caPath);
                    CombatCrossAttnReranker5_226.MaybeReload();
                }
            }

            // 1. Filtering & ordering (sts2.dll IsPlayable parity + official fixed order + Mod sorted)
            var iron = MakeVanillaCharStub(typeof(Ironclad), "IRONCLAD");
            var sil = MakeVanillaCharStub(typeof(Silent), "SILENT");
            var def = MakeVanillaCharStub(typeof(Defect), "DEFECT");
            var nec = MakeVanillaCharStub(typeof(Necrobinder), "NECROBINDER");
            var reg = MakeVanillaCharStub(typeof(Regent), "REGENT");
            var fool = MakeVanillaCharStub(typeof(Fool), "FOOL");

            var deprecatedStub = MakeVanillaCharStub(typeof(DeprecatedCharacter), "DEPRECATED");
            var deprivedStub = MakeVanillaCharStub(typeof(Deprived), "DEPRIVED");
            var randomStub = MakeVanillaCharStub(typeof(RandomCharacter), "RANDOM_CHARACTER");
            var rotatingStub = MakeVanillaCharStub(typeof(RotatingCharacter), "ROTATING_CHARACTER");

            var modChrono = MakeModChar("MOD_CHRONOMANCER", true, false);
            var modAstral = MakeModChar("MOD_ASTRAL_MAGE", true, false);
            var modUnplayableStub = MakeModChar("MOD_TEST_NPC_STUB", false, false);
            var modBrokenDeckStub = MakeModChar("MOD_BROKEN_NULL_DECK", true, true);
            var modNullEntryStub = MakeModChar("", true, false);
            var modSilentTrap = MakeModChar("MOD_SILENT_ECHO", true, false);

            var rawSource = new List<CharacterModel>
            {
                modChrono, fool, deprivedStub, modUnplayableStub, reg, modAstral,
                deprecatedStub, def, modBrokenDeckStub, null, sil, randomStub,
                iron, rotatingStub, nec, modNullEntryStub
            };

            MethodInfo miFilter = typeof(LocalDuoHost).GetMethod("GetAllPlayableCharactersFromSource", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            var vanillaOnly = (List<CharacterModel>)miFilter.Invoke(null, new object[] { rawSource, false });
            var withMods = (List<CharacterModel>)miFilter.Invoke(null, new object[] { rawSource, true });

            Assert(vanillaOnly.Count == 6, "includeModCharacters=false yields exact 6 vanilla characters (got " + vanillaOnly.Count + ")");
            Assert(vanillaOnly[0].Id.Entry == "IRONCLAD" && vanillaOnly[5].Id.Entry == "FOOL",
                "Official order starts IRONCLAD and includes FOOL at index 5");
            Assert(withMods.Count == 8, "includeModCharacters=true yields 6 vanilla + 2 valid Mod chars and drops all stubs (got " + withMods.Count + ")");
            Assert(withMods[5].Id.Entry == "FOOL" && withMods[6].Id.Entry == "MOD_ASTRAL_MAGE" && withMods[7].Id.Entry == "MOD_CHRONOMANCER",
                "Mod chars appended after official chars in lexicographical Entry order");

            // Cycle wraps cleanly across FOOL -> MOD_ASTRAL_MAGE -> MOD_CHRONOMANCER -> IRONCLAD
            int cIdx1 = LocalDuoHost.ComputeNextCycledCharacterIndex(withMods, fool);
            int cIdx2 = LocalDuoHost.ComputeNextCycledCharacterIndex(withMods, modAstral);
            int cIdx3 = LocalDuoHost.ComputeNextCycledCharacterIndex(withMods, modChrono);
            Assert(cIdx1 == 6 && cIdx2 == 7 && cIdx3 == 0, "CycleBotCharacter index wraps seamlessly across Mod characters");

            // Pinned & Label checks (fallback Entry + [MOD] tag even when LocManager inactive)
            CharacterModel pinnedMod = LocalDuoHost.ResolvePinnedCharacter(withMods, "CHARACTER.MOD_CHRONOMANCER");
            Assert(pinnedMod == modChrono, "ResolvePinnedCharacter resolves CHARACTER.MOD_CHRONOMANCER");
            string modLabel = LocalDuoHost.GetBotCharacterButtonLabel(2UL, modChrono);
            string vanLabel = LocalDuoHost.GetBotCharacterButtonLabel(2UL, iron);
            Assert(modLabel.Contains("[MOD]") && modLabel.Contains("MOD_CHRONOMANCER") && modLabel.Contains("AI P2:"),
                "Mod character button label includes [MOD] badge and safe fallback name (" + modLabel + ")");
            Assert(!vanLabel.Contains("[MOD]"), "Vanilla character button label does not carry [MOD] badge (" + vanLabel + ")");

            // Env random vanilla-only switch check
            System.Environment.SetEnvironmentVariable("AITEAMMATE_RANDOM_VANILLA_ONLY", "1");
            MethodInfo miVanSwitch = typeof(LocalDuoHost).GetMethod("ShouldRandomizeVanillaOnlyCharacters", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Assert((bool)miVanSwitch.Invoke(null, null), "AITEAMMATE_RANDOM_VANILLA_ONLY=1 enables vanilla-only random pool");
            System.Environment.SetEnvironmentVariable("AITEAMMATE_RANDOM_VANILLA_ONLY", null);
            Assert(!(bool)miVanSwitch.Invoke(null, null), "Default random pool allows Mod characters");

            // 2. Class resolution + AlphaDefect + Neural neutrality
            var modDeck = new List<CardModel>();
            var modHand = new List<CardModel>();
            Player modBot = MakePlayer(2UL, modChrono, 58, 60, 2, modHand, modDeck);
            Player modTrapBot = MakePlayer(3UL, modSilentTrap, 58, 60, 2, new List<CardModel>(), new List<CardModel>());
            Player p1Van = MakePlayer(1UL, iron, 70, 80, 3, new List<CardModel>(), new List<CardModel>());

            Assert(!AlphaDefectSessionManager.IsSupportedCharacter(modBot), "AlphaDefect IsSupportedCharacter(MOD_CHRONOMANCER) == false");
            Assert(!AlphaDefectSessionManager.IsSupportedCharacter(modTrapBot), "AlphaDefect IsSupportedCharacter(MOD_SILENT_ECHO) == false (never tricked by substring)");
            Assert(!AlphaDefectMacroEngine.IsActiveForPlayer(modBot), "AlphaDefectMacroEngine.IsActiveForPlayer(modBot) == false");

            string clsMod = DeckSynergyEvaluator.ResolveActorCharacterClass(modBot);
            string clsTrap = DeckSynergyEvaluator.ResolveActorCharacterClass(modTrapBot);
            Assert(clsMod == "MOD_CHRONOMANCER", "ResolveActorCharacterClass returns normalized uppercase MOD_CHRONOMANCER (got '" + clsMod + "')");
            Assert(clsTrap == "MOD_SILENT_ECHO", "ResolveActorCharacterClass does NOT misclassify MOD_SILENT_ECHO as SILENT (got '" + clsTrap + "')");

            // Combat & CrossAttn & NNUE & DeepSets neutrality checks
            var enemy = MakeAttackingEnemy(20, 9);
            RunState rs;
            var cs = MakeCombatState(new List<Player> { p1Van, modBot }, new List<Creature> { enemy }, out rs);
            SetFieldOrProp(rs, "<CurrentActIndex>k__BackingField", 0);
            SetFieldOrProp(rs, "<TotalFloor>k__BackingField", 3);

            var modSlash = MakeModCard("MOD_TIME_SLASH", "Time Slash", "造成14点伤害并抽1张牌。", CardType.Attack, TargetType.AnyEnemy, 1, 14, 0, 1, 0, modBot, true, false);
            var modShield = MakeModCard("MOD_AETHER_WARD", "Aether Ward", "获得8点格挡。", CardType.Skill, TargetType.Self, 1, 0, 8, 0, 0, modBot, false, false);
            var modWeak = MakeModCard("MOD_TEMPORAL_SLOW", "Temporal Slow", "对所有敌人施加2层虚弱。抽1张牌。", CardType.Skill, TargetType.AllEnemies, 0, 0, 0, 1, 2, modBot, false, false);
            var modRawTextOnly = MakeModCard("MOD_FLUX_BARRIER", "Flux Barrier", "Gain 6 Block and draw 1 card.", CardType.Skill, TargetType.Self, 1, 0, 0, 0, 0, modBot, false, true);
            modDeck.Add(modSlash);
            modDeck.Add(modShield);
            modDeck.Add(modWeak);
            modDeck.Add(modRawTextOnly);

            var cands = new List<NativeTacticalRlEngine.BeamNode>
            {
                new NativeTacticalRlEngine.BeamNode { Energy = 1, TotalScore = 20.0, Steps = new List<NativePlannedAction>(), Sim = new LearnedValueStore.SimCombatOverlay { SimActorBlock = 8 } },
                new NativeTacticalRlEngine.BeamNode { Energy = 1, TotalScore = 10.0, Steps = new List<NativePlannedAction>(), Sim = new LearnedValueStore.SimCombatOverlay { SimActorBlock = 0 } }
            };
            double rawCa;
            double weightedCa = CombatCrossAttnReranker5_226.EvaluateCandidateResidual(cs, modBot, cands[0], out rawCa);
            Assert(rawCa == 0.0 && weightedCa == 0.0 && !double.IsNaN(weightedCa),
                "CombatCrossAttnReranker5_226 returns neutral 0.0 for unknown Mod character");
            var reranked = CombatCrossAttnReranker5_226.RerankTopK(cs, modBot, cands, new List<double> { 20.0, 10.0 });
            Assert(object.ReferenceEquals(reranked, cands[0]), "CrossAttn RerankTopK preserves candidate[0] cleanly for Mod character");

            double nnueMod = CombatNnueEvaluator5_193.TerminalResidual(cs, modBot, cands[0].Sim, 1, 1.0, 9.0, false, false, 20.0);
            Assert(nnueMod == 0.0 && !double.IsNaN(nnueMod), "CombatNnueEvaluator5_193 returns neutral 0.0 for unknown Mod character");

            double dsCardMod = DeckDeepSetsEvaluator5_195.ScoreMarginalResidual(modSlash, modBot, rs);
            double caDraftMod = CrossAttnDraftEvaluator5_208.ScoreCardMarginalResidual(modSlash, modBot, rs);
            Assert(dsCardMod == 0.0 && caDraftMod == 0.0, "Draft neural evaluators return neutral 0.0 for unknown Mod character");

            // 3. E2E Macro + Combat pipeline for Mod character
            // Step A: CardReward 3-pick-1
            var trapCurseCard = MakeModCard("MOD_VOID_PENANCE", "Void Penance", "Add 1 Curse and lose 1 Max Energy.", CardType.Skill, TargetType.Self, 1, 0, 0, 0, 0, modBot, false, true);
            var lowFillerCard = MakeModCard("MOD_CRUDE_PEBBLE", "Crude Pebble", "Deal 2 damage.", CardType.Attack, TargetType.AnyEnemy, 1, 2, 0, 0, 0, modBot, false, false);
            var rewardOpts = new CardModel[] { trapCurseCard, modSlash, lowFillerCard };
            double[] st, nn, dsArr, caArr;
            double[] cardTotals = DeckSynergyEvaluator.ScoreCardScreenCandidates(rewardOpts, modBot, rs, true, out st, out nn, out dsArr, out caArr);
            for (int i = 0; i < rewardOpts.Length; i++)
            {
                if (ModTextSemanticScorer.IsThirdPartyModEntity(rewardOpts[i]))
                    cardTotals[i] += ModAdaptiveLedger.ScoreModCard(rewardOpts[i]);
                Assert(!double.IsNaN(cardTotals[i]) && !double.IsInfinity(cardTotals[i]), "CardReward score finite for option " + i);
            }
            int bestCardIdx = 0;
            for (int i = 1; i < cardTotals.Length; i++) if (cardTotals[i] > cardTotals[bestCardIdx]) bestCardIdx = i;
            Assert(bestCardIdx == 1, "CardReward 3-pick-1 selects MOD_TIME_SLASH over curse-trap & filler (picked idx=" + bestCardIdx + ")");

            // Step B: Relic Choice
            var relGood = MakeModRelic("MOD_CHRONO_CORE", "Chrono Core", "At the start of each turn, gain 1 Energy and draw 1 card.");
            var relBad = MakeModRelic("MOD_SHATTERED_CLOCK", "Shattered Clock", "Cannot gain Block and lose 1 Max Energy.");
            var relMid = MakeModRelic("MOD_BRONZE_PLATE", "Bronze Plate", "Gain 5 Block.");
            var relicList = new List<RelicModel> { relBad, relMid, relGood };
            string pickId, src, coreErr, scoresStr;
            int chosenRelIdx;
            RelicModel pickedRelic = FlowCoordinator.EvaluateRelicSelection(modBot, relicList, null, out pickId, out src, out chosenRelIdx, out coreErr, out scoresStr);
            Assert(pickedRelic == relGood && chosenRelIdx == 2,
                "EvaluateRelicSelection selects MOD_CHRONO_CORE without AlphaDefect/crash (picked=" + pickId + " idx=" + chosenRelIdx + ")");

            // Step C: Campfire RestSite (High HP -> Smith, Low HP -> Heal)
            var restCands = new List<RestSiteOptionCandidate>
            {
                new RestSiteOptionCandidate { Index = 0, Kind = "Heal", RawKind = "Heal", IsEnabled = true },
                new RestSiteOptionCandidate { Index = 1, Kind = "Smith", RawKind = "Smith", IsEnabled = true }
            };
            string restKindHigh, restKindLow;
            int idxHigh = RestSiteDecisionEvaluator.SelectBestIndex(restCands, modBot, p1Van, rs, 58.0 / 60.0, 0.90, 2, 18.0, out restKindHigh, false, 58);
            SetFieldOrProp(modBot.Creature, "_currentHp", 12);
            int idxLow = RestSiteDecisionEvaluator.SelectBestIndex(restCands, modBot, p1Van, rs, 12.0 / 60.0, 0.90, 2, 18.0, out restKindLow, false, 12);
            SetFieldOrProp(modBot.Creature, "_currentHp", 58);
            Assert(idxHigh == 1 && restKindHigh == "Smith", "RestSite picks Smith at high HP 58/60 (got " + restKindHigh + ")");
            Assert(idxLow == 0 && restKindLow == "Heal", "RestSite picks Heal at low HP 12/60 (got " + restKindLow + ")");

            // Step D: In-combat DecideLiveDetailed (custom Mod hand + LocalContext.NetId try-finally restoration)
            modHand.Add(modSlash);
            modHand.Add(modShield);
            modHand.Add(modWeak);
            modHand.Add(modRawTextOnly);

            LocalContext.NetId = 1UL;
            var engine = new NativeTacticalRlEngine();
            List<NativePlannedAction> plan = engine.DecideLiveDetailed(cs, modBot);
            Assert(LocalContext.NetId == 1UL, "DecideLiveDetailed strictly restores LocalContext.NetId=1 via try-finally");
            Assert(plan != null && plan.Count >= 2, "DecideLiveDetailed returns non-trivial legal action sequence (count=" + (plan != null ? plan.Count : 0) + ")");
            bool hasPlay = false;
            bool endsWithEndTurn = plan != null && plan.Count > 0 && plan[plan.Count - 1].Action != null && plan[plan.Count - 1].Action.Kind == "end_turn";
            if (plan != null)
            {
                for (int i = 0; i < plan.Count; i++)
                {
                    if (plan[i].Action != null && plan[i].Action.Kind == "play_card") hasPlay = true;
                }
            }
            Assert(hasPlay && endsWithEndTurn, "Mod character combat plan plays >=1 Mod card cleanly and terminates with end_turn");
        }
        finally
        {
            ModAdaptiveLedger.ExplicitLedgerPathForTests = null;
            System.Environment.SetEnvironmentVariable("AITEAMMATE_COMBAT_CROSS_ATTN_PATH", null);
            System.Environment.SetEnvironmentVariable("AITEAMMATE_RANDOM_VANILLA_ONLY", null);
            try { if (File.Exists(tmpLedger)) File.Delete(tmpLedger); } catch { }
        }

        Console.WriteLine("CSHARP_SUMMARY pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    duo_src = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    ad_sess_src = (REPO / "src" / "AlphaDefect" / "AlphaDefectSessionManager.cs").read_text(encoding="utf-8")
    btr_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8")
    ca_src = (REPO / "src" / "CombatCrossAttnReranker5_226.cs").read_text(encoding="utf-8")
    nnue_src = (REPO / "src" / "CombatNnueEvaluator5_193.cs").read_text(encoding="utf-8")
    ds_src = (REPO / "src" / "DeckDeepSetsEvaluator5_195.cs").read_text(encoding="utf-8")
    cad_src = (REPO / "src" / "CrossAttnDraftEvaluator5_208.cs").read_text(encoding="utf-8")
    env_src = (REPO / "src" / "DualCombatEnv.cs").read_text(encoding="utf-8")

    # 1. Static source-contract checks
    check("GetAllPlayableCharacters(bool includeModCharacters)" in duo_src,
          "LocalDuoHost declares GetAllPlayableCharacters(bool includeModCharacters)")
    check("GetAllPlayableCharactersFromSource(" in duo_src and "c.IsPlayable" in duo_src and "c.StartingDeck != null" in duo_src,
          "GetAllPlayableCharacters filters by sts2.dll CharacterModel.IsPlayable + StartingDeck != null")

    screen_order_slice = slice_between(duo_src, "private static List<CharacterModel> GetCharactersInScreenOrder(", "private static void CycleBotCharacter(")
    cycle_slice = slice_between(duo_src, "private static void CycleBotCharacter(", "private static void RefreshBotCharButtonText(")
    check("GetCharactersInScreenOrder(screen)" in cycle_slice
          and "_charButtonContainer" in screen_order_slice
          and "GetAllPlayableCharacters(true)" in screen_order_slice
          and "GetOfficialPlayableCharacters" not in cycle_slice,
          "CycleBotCharacter follows screen left-to-right _charButtonContainer order with GetAllPlayableCharacters(true) fallback")

    rand_slice = slice_between(duo_src, "private static void RandomizeDuoCharacters(", "private static void TickAutoTestDriver(")
    check("GetAllPlayableCharacters(true)" in rand_slice and "ShouldRandomizeVanillaOnlyCharacters()" in rand_slice
          and "AITEAMMATE_RANDOM_VANILLA_ONLY" in duo_src and "ResolvePinnedCharacter(allChars, envP2)" in rand_slice,
          "RandomizeDuoCharacters supports all playable Mod chars, AITEAMMATE_RANDOM_VANILLA_ONLY, and AITEAMMATE_P2_CHAR")

    label_slice = slice_between(duo_src, "public static string GetBotCharacterButtonLabel(", "public static int ComputeNextCycledCharacterIndex(")
    check("ch.Title" in label_slice and "GetFormattedText()" in label_slice and "[MOD]" in label_slice,
          "GetBotCharacterButtonLabel reads localized Title with try-catch fallback and [MOD] badge")

    ad_supp_slice = slice_between(ad_sess_src, "public static bool IsSupportedCharacter(", "public static bool TryGetCharacterSpec(")
    check("IsThirdPartyModEntity(player.Character)" in ad_supp_slice,
          "AlphaDefectSessionManager.IsSupportedCharacter rejects third-party Mod characters cleanly")

    cls_slice = slice_between(btr_src, "public static string ResolveActorCharacterClass(", "public static int TryGetActorOrbSlotCount(")
    check("IsThirdPartyModEntity(ch)" in cls_slice and "return e;" in cls_slice,
          "ResolveActorCharacterClass returns normalized uppercase Entry without vanilla misclassification")

    check("IsUnknownCharacterActor(" in ca_src and "if (ModTextSemanticScorer.IsThirdPartyModEntity(p.Character)) return 0;" in ca_src,
          "CombatCrossAttnReranker5_226 routes unknown Mod characters cleanly to neutral 0/skip")
    check("IsUnknownCharacterActor(actor)" in nnue_src,
          "CombatNnueEvaluator5_193 safely skips unknown Mod character actor")
    check("IsUnknownCharacterActor(actor)" in ds_src and "IsUnknownCharacterActor(actor)" in cad_src,
          "DeckDeepSetsEvaluator5_195 & CrossAttnDraftEvaluator5_208 safely skip unknown Mod character actor")
    check("p.Character.Id != null" in env_src,
          "DualCombatEnv guards p.Character.Id null check cleanly")

    # C# 5 safety on newly modified slices
    check_slices = "\n".join([
        slice_between(duo_src, "internal static bool IsOfficialPlayableCharacterEntry(", "private static void TickAutoTestDriver("),
        label_slice,
        cycle_slice,
        ad_supp_slice,
        cls_slice,
        slice_between(ca_src, "internal static int ResolveCharacterIndex(", "public static int ResolveMonsterIndexFromString("),
    ])
    stripped = strip_comments_and_strings(check_slices)
    for pat, label in [
        (r"\?\.", "null-conditional ?."),
        (r"\?\[", "null-conditional ?["),
        (r"\bnameof\s*\(", "nameof()"),
        (r"\bout\s+var\b", "out var"),
        (r"\bout\s+_\b", "out _"),
        (r"\?\?=", "??="),
    ]:
        check(re.search(pat, stripped) is None, f"No C# 6+ {label} in touched v1.2.0-M1 slices")
    check('$\"' not in check_slices, "No C# 6+ interpolated string $\" in touched slices")

    # Protected assets check
    git_res = subprocess.run(["git", "-C", str(REPO), "status", "--porcelain"], capture_output=True, text=True, check=False)
    dirty = git_res.stdout
    for protected in ("card_scores.json", "CombatSolver.dll", "SpireStrategist.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(protected not in dirty, f"Protected asset untouched in git status: {protected}")

    check(REPO_DLL.exists() and GAME_DLL.exists() and sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
          "Dual-side AiTeammate.dll exists and SHA-256 matches")

    # 2. Compile & run C# offline unit harness
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5280Runner.cs"
    exe_path = scratch_bin / "Test5280Runner.exe"
    rc_path = scratch_bin / "Test5280Runner.runtimeconfig.json"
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
    check(comp.returncode == 0, f"C# Test5280Runner compiled cleanly (rc={comp.returncode})")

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
                str(GAME_MOD_DIR),
            ],
            capture_output=True, text=True, encoding="utf-8", errors="replace", check=False,
        )
        if run.stdout:
            print(run.stdout)
        if run.stderr:
            print(run.stderr)
        check(run.returncode == 0, f"C# Test5280Runner passed all assertions (rc={run.returncode})")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"FINAL_SUMMARY pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
