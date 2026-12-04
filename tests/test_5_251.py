#!/usr/bin/env python3
"""Directive #5.251 verification suite (AlphaDefect Phase 2B — Shop, Map Route, Event + Default Backend + Canaries):
1. Default Backend & Fail-Open:
   - `AITEAMMATE_MACRO_BACKEND` unset defaults to `alphadefect` in both C# (`AlphaDefectSessionManager`) and Python (`headless_climb_runner.py`).
   - Invalid ONNX path fails open cleanly (`GetOrLoadByModelSpec` returns null without throwing).
2. Independent Canary Switches:
   - `AITEAMMATE_AD_SHOP`, `AITEAMMATE_AD_MAP`, `AITEAMMATE_AD_EVENT` default to enabled (`true`).
   - Setting each to `"0"` disables only that entrypoint (`shop-canary-disabled`, `map-canary-disabled`, `event-canary-disabled`).
3. 12 Real `sts2.dll` Scenarios Golden Parity vs PyTorch `PolicyValueNet`:
   - 4 Shop scenarios (`DecisionKind=8`, affordable + locked `TokPower`, `MembershipCard` discount `F4..F6`, `SPECIAL:SHOP_REMOVAL`, + `TO_REMOVE` `CardSelect`).
   - 4 Map Route scenarios (`DecisionKind=11`, real `ActMap` DAG, `TokMapNode`, `TokRouteSummary` DP, + multi-AI `ConsensusMapVote`).
   - 4 Event scenarios (`DecisionKind=6`, standard events + locked option filtering + safe co-op/OOV fallback).
   - Verifies `max_logit_diff < 1e-4`, `max_val_diff < 1e-4`, and 100% (12/12) Top-1 agreement.
4. Optional `--with-godot` real Godot headless smoke check (requires active OS Steam session).
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np
import torch

REPO = Path(r"F:\dev\AiTeammate")
ML_DIR = REPO / "ml" / "alphadefect"
REF_PY = REPO / "scratch" / "alphadefect_ref" / "python"
REF_WEIGHTS = REPO / "scratch" / "alphadefect_ref" / "weights"
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
RUNNER = REPO / "scripts" / "headless_climb_runner.py"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

if str(ML_DIR) not in sys.path:
    sys.path.insert(0, str(ML_DIR))
if str(REF_PY) not in sys.path:
    sys.path.insert(0, str(REF_PY))
if str(REPO / "scripts") not in sys.path:
    sys.path.insert(0, str(REPO / "scripts"))

import headless_climb_runner  # noqa: E402
from export_macro_onnx import CHAR_SPECS, load_reference_net  # noqa: E402
from sts2env.protocol import Obs  # noqa: E402
from sts2rl.features import Ragged, collate_ragged  # noqa: E402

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


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AiTeammate.AlphaDefect;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;

public static class Test5251Runner
{
    static int _pass = 0;
    static int _fail = 0;
    static Assembly _stsAsm;
    static readonly BindingFlags BF = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static T Instantiate<T>(string fullName) where T : class
    {
        Type t = _stsAsm.GetType(fullName, true);
        return (T)Activator.CreateInstance(t, true);
    }

    static EventOption MakeEventOption(string textKey, bool isLocked, bool isProceed)
    {
        EventOption eo = (EventOption)RuntimeHelpers.GetUninitializedObject(typeof(EventOption));
        FieldInfo fKey = typeof(EventOption).GetField("<TextKey>k__BackingField", BF);
        if (fKey != null) fKey.SetValue(eo, textKey);
        FieldInfo fLock = typeof(EventOption).GetField("<IsLocked>k__BackingField", BF);
        if (fLock != null) fLock.SetValue(eo, isLocked);
        FieldInfo fProc = typeof(EventOption).GetField("<IsProceed>k__BackingField", BF);
        if (fProc != null) fProc.SetValue(eo, isProceed);
        return eo;
    }

    static CardModel MkCard(string cname, Player owner)
    {
        CardModel canonical = Instantiate<CardModel>("MegaCrit.Sts2.Core.Models.Cards." + cname);
        CardModel c = (CardModel)canonical.ClonePreservingMutability();
        if (!c.IsMutable)
        {
            FieldInfo fMut = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BF);
            if (fMut != null) fMut.SetValue(c, true);
        }
        try { typeof(CardModel).GetField("_owner", BF).SetValue(c, owner); } catch { }
        return c;
    }

    static RelicModel MkRelic(string rname)
    {
        RelicModel r = Instantiate<RelicModel>("MegaCrit.Sts2.Core.Models.Relics." + rname);
        RelicModel m = (RelicModel)r.ClonePreservingMutability();
        if (!m.IsMutable)
        {
            FieldInfo fMut = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BF);
            if (fMut != null) fMut.SetValue(m, true);
        }
        return m;
    }

    static PotionModel MkPotion(string pname)
    {
        PotionModel p = Instantiate<PotionModel>("MegaCrit.Sts2.Core.Models.Potions." + pname);
        PotionModel m = (PotionModel)p.ClonePreservingMutability();
        if (!m.IsMutable)
        {
            FieldInfo fMut = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BF);
            if (fMut != null) fMut.SetValue(m, true);
        }
        return m;
    }

    static Player MakePlayerOnly(string charName, ulong netId, int hp, int maxHp, int gold, string[] deckCards, string[] relicNames, string[] potionNames)
    {
        CharacterModel ch = Instantiate<CharacterModel>("MegaCrit.Sts2.Core.Models.Characters." + charName);
        Player player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        typeof(Player).GetField("<Character>k__BackingField", BF).SetValue(player, ch);
        typeof(Player).GetField("<NetId>k__BackingField", BF).SetValue(player, netId);
        typeof(Player).GetField("_gold", BF).SetValue(player, gold);
        typeof(Player).GetField("<MaxEnergy>k__BackingField", BF).SetValue(player, 3);
        typeof(Player).GetField("<BaseOrbSlotCount>k__BackingField", BF).SetValue(player, 0);

        object extraFields = Activator.CreateInstance(_stsAsm.GetType("MegaCrit.Sts2.Core.Entities.Players.ExtraPlayerFields"), true);
        if (extraFields != null) typeof(Player).GetField("<ExtraFields>k__BackingField", BF).SetValue(player, extraFields);

        Creature cr = (Creature)RuntimeHelpers.GetUninitializedObject(typeof(Creature));
        typeof(Creature).GetField("<Player>k__BackingField", BF).SetValue(cr, player);
        typeof(Creature).GetField("_currentHp", BF).SetValue(cr, hp);
        typeof(Creature).GetField("_maxHp", BF).SetValue(cr, maxHp);
        typeof(Creature).GetField("_powers", BF).SetValue(cr, new List<PowerModel>());
        typeof(Player).GetField("<Creature>k__BackingField", BF).SetValue(player, cr);

        CardPile deck = new CardPile(PileType.Deck);
        List<CardModel> pileCards = typeof(CardPile).GetField("_cards", BF).GetValue(deck) as List<CardModel>;
        if (deckCards != null && pileCards != null)
        {
            for (int i = 0; i < deckCards.Length; i++) pileCards.Add(MkCard(deckCards[i], player));
        }
        typeof(Player).GetField("<Deck>k__BackingField", BF).SetValue(player, deck);

        List<RelicModel> relics = new List<RelicModel>();
        if (relicNames != null)
        {
            for (int i = 0; i < relicNames.Length; i++)
            {
                RelicModel rm = MkRelic(relicNames[i]);
                try { typeof(RelicModel).GetField("_owner", BF).SetValue(rm, player); } catch { }
                relics.Add(rm);
            }
        }
        typeof(Player).GetField("_relics", BF).SetValue(player, relics);

        List<PotionModel> slots = new List<PotionModel>(3);
        for (int i = 0; i < 3; i++)
        {
            if (potionNames != null && i < potionNames.Length && !string.IsNullOrEmpty(potionNames[i]))
            {
                PotionModel pm = MkPotion(potionNames[i]);
                try { typeof(PotionModel).GetField("_owner", BF).SetValue(pm, player); } catch { }
                slots.Add(pm);
            }
            else slots.Add(null);
        }
        typeof(Player).GetField("_potionSlots", BF).SetValue(player, slots);
        return player;
    }

    static RunState MakeRun(
        string charClass, string actClass, int actIdx, int totalFloor, int asc,
        int hp, int maxHp, int gold, string[] deckCards, string[] relicIds, string[] potionIds,
        out Player player)
    {
        player = MakePlayerOnly(charClass, 1UL, hp, maxHp, gold, deckCards, relicIds, potionIds);
        ActModel act = Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts." + actClass);
        RunState rs = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        typeof(RunState).GetField("_players", BF).SetValue(rs, new List<Player> { player });
        ActModel[] acts = new ActModel[] {
            actIdx == 0 ? act : Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts.Overgrowth"),
            actIdx == 1 ? act : Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts.Hive"),
            actIdx == 2 ? act : Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts.Glory")
        };
        typeof(RunState).GetField("<Acts>k__BackingField", BF).SetValue(rs, acts);
        typeof(RunState).GetField("_currentActIndex", BF).SetValue(rs, actIdx);
        typeof(RunState).GetField("<AscensionLevel>k__BackingField", BF).SetValue(rs, asc);
        typeof(RunState).GetField("_visitedMapCoords", BF).SetValue(rs, new List<MapCoord>());
        typeof(RunState).GetField("_currentRooms", BF).SetValue(rs, new List<AbstractRoom>());
        typeof(RunState).GetField("_visitedEventIds", BF).SetValue(rs, new HashSet<ModelId>());
        typeof(RunState).GetField("_allCards", BF).SetValue(rs, new List<CardModel>());
        List<List<MapPointHistoryEntry>> mph = new List<List<MapPointHistoryEntry>>();
        for (int ai = 0; ai <= actIdx; ai++)
        {
            List<MapPointHistoryEntry> entries = new List<MapPointHistoryEntry>();
            if (ai == actIdx) for (int fi = 0; fi < totalFloor; fi++) entries.Add(null);
            mph.Add(entries);
        }
        typeof(RunState).GetField("_mapPointHistory", BF).SetValue(rs, mph);
        typeof(Player).GetField("_runState", BF).SetValue(player, rs);
        return rs;
    }

    static ActMap MakeSyntheticMap(RunState rs)
    {
        Type mapType = _stsAsm.GetType("MegaCrit.Sts2.Core.Map.StandardActMap");
        if (mapType == null)
        {
            foreach (Type t in _stsAsm.GetTypes())
            {
                if (!t.IsAbstract && typeof(ActMap).IsAssignableFrom(t)) { mapType = t; break; }
            }
        }
        ActMap map = (ActMap)RuntimeHelpers.GetUninitializedObject(mapType);
        MapPoint start = new MapPoint(3, 0);
        start.PointType = MapPointType.Ancient;

        MapPoint n0 = new MapPoint(1, 1); n0.PointType = MapPointType.Monster;
        MapPoint n1 = new MapPoint(3, 1); n1.PointType = MapPointType.Unknown;
        MapPoint n2 = new MapPoint(5, 1); n2.PointType = MapPointType.Shop;

        MapPoint m0 = new MapPoint(2, 2); m0.PointType = MapPointType.Elite;
        MapPoint m1 = new MapPoint(4, 2); m1.PointType = MapPointType.RestSite;

        MapPoint boss = new MapPoint(3, 3); boss.PointType = MapPointType.Boss;

        start.AddChildPoint(n0);
        start.AddChildPoint(n1);
        start.AddChildPoint(n2);
        n0.AddChildPoint(m0);
        n1.AddChildPoint(m0);
        n1.AddChildPoint(m1);
        n2.AddChildPoint(m1);
        m0.AddChildPoint(boss);
        m1.AddChildPoint(boss);

        foreach (FieldInfo fi in mapType.GetFields(BF))
        {
            if (fi.FieldType == typeof(MapPoint[,]))
            {
                MapPoint[,] grid = new MapPoint[7, 4];
                grid[3, 0] = start;
                grid[1, 1] = n0; grid[3, 1] = n1; grid[5, 1] = n2;
                grid[2, 2] = m0; grid[4, 2] = m1;
                grid[3, 3] = boss;
                fi.SetValue(map, grid);
            }
            else if (fi.FieldType == typeof(MapPoint))
            {
                if (fi.Name.IndexOf("Start", StringComparison.OrdinalIgnoreCase) >= 0) fi.SetValue(map, start);
                else if (fi.Name.IndexOf("Second", StringComparison.OrdinalIgnoreCase) >= 0) fi.SetValue(map, null);
                else if (fi.Name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0) fi.SetValue(map, boss);
            }
        }
        foreach (FieldInfo fi in typeof(ActMap).GetFields(BF))
        {
            if (fi.FieldType == typeof(MapPoint[,]))
            {
                MapPoint[,] grid = new MapPoint[7, 4];
                grid[3, 0] = start;
                grid[1, 1] = n0; grid[3, 1] = n1; grid[5, 1] = n2;
                grid[2, 2] = m0; grid[4, 2] = m1;
                grid[3, 3] = boss;
                fi.SetValue(map, grid);
            }
            else if (fi.FieldType == typeof(MapPoint))
            {
                if (fi.Name.IndexOf("Start", StringComparison.OrdinalIgnoreCase) >= 0) fi.SetValue(map, start);
                else if (fi.Name.IndexOf("Second", StringComparison.OrdinalIgnoreCase) >= 0) fi.SetValue(map, null);
                else if (fi.Name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0) fi.SetValue(map, boss);
            }
        }
        var vis = typeof(RunState).GetField("_visitedMapCoords", BF).GetValue(rs) as List<MapCoord>;
        if (vis != null) vis.Add(start.coord);

        PropertyInfo pMap = typeof(RunState).GetProperty("Map", BF);
        if (pMap != null && pMap.CanWrite) pMap.SetValue(rs, map, null);
        FieldInfo fMap1 = typeof(RunState).GetField("<Map>k__BackingField", BF);
        if (fMap1 != null) fMap1.SetValue(rs, map);
        FieldInfo fMap2 = typeof(RunState).GetField("_map", BF);
        if (fMap2 != null) fMap2.SetValue(rs, map);
        return map;
    }

    static CardModel unused_dummy_placeholder;

    static void WriteFrameJson(StreamWriter sw, string id, string charKey, MacroEncodedFrame f, MacroDecisionResult res)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"id\":\"").Append(id).Append("\",");
        sb.Append("\"char\":\"").Append(charKey).Append("\",");
        sb.Append("\"num_tokens\":").Append(f.NumTokens).Append(",");
        sb.Append("\"num_cands\":").Append(f.NumCands).Append(",");
        sb.Append("\"tok_feats_stride\":").Append(f.TokFeatsStride).Append(",");
        sb.Append("\"cand_feats_stride\":").Append(f.CandFeatsStride).Append(",");
        sb.Append("\"header\":[");
        for (int i = 0; i < f.Header.Length; i++) { if (i > 0) sb.Append(","); sb.Append(f.Header[i]); }
        sb.Append("],\"tok_ints\":[");
        for (int i = 0; i < f.TokInts.Length; i++) { if (i > 0) sb.Append(","); sb.Append(f.TokInts[i]); }
        sb.Append("],\"tok_feats\":[");
        for (int i = 0; i < f.TokFeats.Length; i++) { if (i > 0) sb.Append(","); sb.Append(f.TokFeats[i].ToString("R", CultureInfo.InvariantCulture)); }
        sb.Append("],\"cand_ints\":[");
        for (int i = 0; i < f.CandInts.Length; i++) { if (i > 0) sb.Append(","); sb.Append(f.CandInts[i]); }
        sb.Append("],\"cand_feats\":[");
        for (int i = 0; i < f.CandFeats.Length; i++) { if (i > 0) sb.Append(","); sb.Append(f.CandFeats[i].ToString("R", CultureInfo.InvariantCulture)); }
        sb.Append("],\"cand_logits\":[");
        for (int i = 0; i < res.AllLogits.Length; i++) { if (i > 0) sb.Append(","); sb.Append(res.AllLogits[i].ToString("R", CultureInfo.InvariantCulture)); }
        sb.Append("],\"state_value\":").Append(res.StateValue.ToString("R", CultureInfo.InvariantCulture)).Append("}");
        sw.WriteLine(sb.ToString());
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate";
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
        return RunAll(args[0]);
    }

    private delegate void NoOpNativeDelegate();
    private static readonly NoOpNativeDelegate _keepAliveNoOp = new NoOpNativeDelegate(NoOpNative);
    private static void NoOpNative() { }

    private static void InstallTestGodotShim()
    {
        try
        {
            Assembly godotAsm = typeof(Godot.GodotObject).Assembly;
            Type nf = godotAsm.GetType("Godot.NativeInterop.NativeFuncs");
            if (nf == null) return;
            Type cb = nf.GetNestedType("UnmanagedCallbacks", BindingFlags.NonPublic | BindingFlags.Public);
            if (cb == null) return;
            int size = System.Runtime.InteropServices.Marshal.SizeOf(cb);
            IntPtr table = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
            IntPtr fnPtr = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_keepAliveNoOp);
            int slots = size / IntPtr.Size;
            for (int i = 0; i < slots; i++)
            {
                System.Runtime.InteropServices.Marshal.WriteIntPtr(table, i * IntPtr.Size, fnPtr);
            }
            MethodInfo mInit = nf.GetMethod("Initialize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (mInit != null) mInit.Invoke(null, new object[] { table, size });
        }
        catch (Exception ex)
        {
            Console.WriteLine("[WARN] InstallTestGodotShim: " + ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll(string outPath)
    {
        InstallTestGodotShim();
        _stsAsm = typeof(CardModel).Assembly;
        try { ModelDb.Init(); } catch { }
        OrtNativeBootstrap.EnsureInitialized();
        AlphaDefectSessionManager.ClearCache();

        // 1. Default backend + Fail-open + Canary Switches
        Environment.SetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_SHOP", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_MAP", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_EVENT", null);
        Check(AlphaDefectSessionManager.GetMacroBackendMode() == "alphadefect", "Default backend is alphadefect");
        Check(AlphaDefectSessionManager.IsShopCanaryEnabled() && !AlphaDefectSessionManager.IsMapCanaryEnabled() && AlphaDefectSessionManager.IsEventCanaryEnabled(),
            "Shop and Event canaries default enabled, Map canary defaults disabled (#5.254)");

        var badSess = AlphaDefectSessionManager.GetOrLoadByModelSpec("BAD_SPEC", @"F:\nonexistent\bad.onnx", @"F:\nonexistent\bad.json", true);
        Check(badSess == null, "Invalid ONNX path fails open cleanly (returns null)");

        Player pIc;
        RunState rsIc = MakeRun("Ironclad", "Overgrowth", 0, 5, 0, 68, 80, 220,
            new string[] { "StrikeIronclad", "StrikeIronclad", "DefendIronclad", "Bash", "PommelStrike" },
            new string[] { "BurningBlood" }, new string[] { "FirePotion" }, out pIc);
        MakeSyntheticMap(rsIc);

        // Shop offers (with MembershipCard + Card + Relic + Potion + Removal + unaffordable Relic)
        var shopOffers = new List<AlphaDefectMacroObs.ShopOfferItem> {
            new AlphaDefectMacroObs.ShopOfferItem { Category = 1, Card = MkCard("BattleTrance", pIc), Cost = 75, IsStocked = true, Label = "card:BATTLE_TRANCE" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 2, Relic = MkRelic("MembershipCard"), Cost = 150, IsStocked = true, Label = "relic:MEMBERSHIP_CARD" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 3, Potion = MkPotion("BlockPotion"), Cost = 50, IsStocked = true, Label = "potion:BLOCK_POTION" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 4, EntryObject = new object(), Cost = 75, IsStocked = true, Label = "remove_card" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 2, Relic = MkRelic("Vajra"), Cost = 320, IsStocked = true, Label = "relic:VAJRA_EXPENSIVE" }
        };

        // Canary OFF tests
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_SHOP", "0");
        Check(AlphaDefectMacroEngine.EvaluateShop(pIc, rsIc, shopOffers).FallbackReason == "shop-canary-disabled", "AITEAMMATE_AD_SHOP=0 disables Shop");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_SHOP", "1");

        var travelNodes = AlphaDefectMacroObs.TravelableNodes(rsIc);
        Check(travelNodes.Count == 3, "Synthetic ActMap TravelableNodes count == 3");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_MAP", "0");
        string dummySum;
        Check(AlphaDefectMacroEngine.ConsensusMapVote(new Player[] { pIc }, rsIc, travelNodes, out dummySum).FallbackReason == "map-canary-disabled",
            "AITEAMMATE_AD_MAP=0 disables Map");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_MAP", "1");

        EventModel ecEv = Instantiate<EventModel>("MegaCrit.Sts2.Core.Models.Events.EndlessConveyor");
        var evOpts = new List<EventOption> {
            MakeEventOption("ENDLESS_CONVEYOR.pages.INITIAL.options.GRAB_SOMETHING", false, false),
            MakeEventOption("ENDLESS_CONVEYOR.pages.INITIAL.options.OBSERVE_CHEF", false, false),
            MakeEventOption("ENDLESS_CONVEYOR.pages.INITIAL.options.LEAVE", true, false)
        };
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_EVENT", "0");
        Check(AlphaDefectMacroEngine.EvaluateEvent(pIc, rsIc, ecEv, evOpts).FallbackReason == "event-canary-disabled",
            "AITEAMMATE_AD_EVENT=0 disables Event");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_EVENT", "1");

        // OOV co-op event fallback test
        EventModel fakeCoopEv = Instantiate<EventModel>("MegaCrit.Sts2.Core.Models.Events.EndlessConveyor");
        var oovOpts = new List<EventOption> {
            MakeEventOption("COOP_EXCLUSIVE_FAKE.pages.INITIAL.options.UNMAPPED_A", false, false),
            MakeEventOption("COOP_EXCLUSIVE_FAKE.pages.INITIAL.options.UNMAPPED_B", false, false)
        };
        var oovRes = AlphaDefectMacroEngine.EvaluateEvent(pIc, rsIc, fakeCoopEv, oovOpts);
        Check(!oovRes.Success && oovRes.FallbackReason.StartsWith("unmapped-coop-or-oov-event:", StringComparison.Ordinal),
            "Unmapped co-op/OOV event triggers safe fallback: " + oovRes.FallbackReason);

        // Multi-AI ConsensusMapVote test (IRONCLAD + SILENT)
        Player pSil;
        RunState rsSil = MakeRun("Silent", "Overgrowth", 0, 5, 0, 55, 70, 120,
            new string[] { "StrikeSilent", "DefendSilent", "Neutralize", "Survivor", "Dash" },
            new string[] { "RingOfTheSnake" }, null, out pSil);
        MakeSyntheticMap(rsSil);
        string consSummary;
        var consRes = AlphaDefectMacroEngine.ConsensusMapVote(new Player[] { pIc, pSil }, rsIc, travelNodes, out consSummary);
        Check(consRes.Success && consRes.ChosenIndex >= 0 && consRes.ChosenIndex < travelNodes.Count && consSummary.Contains("voters=2"),
            "ConsensusMapVote aggregates 2 AI voters cleanly: " + consSummary);

        // Verify Shop MembershipCard cand_feats + locked TokPower + TO_REMOVE SelectPrompt
        var icSess = AlphaDefectSessionManager.GetOrLoadForCharacter("IRONCLAD");
        var shopFrameCheck = AlphaDefectMacroObs.BuildShopFrame(pIc, rsIc, shopOffers, icSess.Vocab, icSess.ObsFormat);
        bool hasMemberF5 = Math.Abs(shopFrameCheck.CandFeats[1 * shopFrameCheck.CandFeatsStride + 5] - 1f) < 1e-5f;
        bool hasDiscF4 = Math.Abs(shopFrameCheck.CandFeats[0 * shopFrameCheck.CandFeatsStride + 4] - 37f) < 1e-5f;
        bool hasLockedTokPower = false;
        for (int ti = 0; ti < shopFrameCheck.NumTokens; ti++)
        {
            if (shopFrameCheck.TokInts[ti * 5 + 0] == AlphaDefectMacroObs.TokPower
                && shopFrameCheck.TokInts[ti * 5 + 3] == 0
                && Math.Abs(shopFrameCheck.TokFeats[ti * shopFrameCheck.TokFeatsStride + 17] - 1f) < 1e-5f)
            {
                hasLockedTokPower = true;
            }
        }
        Check(hasMemberF5 && hasDiscF4 && hasLockedTokPower,
            "Shop frame encodes MembershipCard F4/F5 and locked unaffordable TokPower");

        var remFrameCheck = AlphaDefectMacroObs.BuildCardSelectDeckFrame(
            pIc, rsIc, new List<CardModel>(pIc.Deck.Cards), 2, 1, 1, false, null, icSess.Vocab, icSess.ObsFormat);
        bool hasToRemovePrompt = false;
        for (int ti = 0; ti < remFrameCheck.NumTokens; ti++)
        {
            if (remFrameCheck.TokInts[ti * 5 + 0] == AlphaDefectMacroObs.TokSelectPrompt
                && Math.Abs(remFrameCheck.TokFeats[ti * remFrameCheck.TokFeatsStride + 2] - 1f) < 1e-5f
                && Math.Abs(remFrameCheck.TokFeats[ti * remFrameCheck.TokFeatsStride + 14] - 1f) < 1e-5f)
            {
                hasToRemovePrompt = true;
            }
        }
        Check(hasToRemovePrompt, "TO_REMOVE CardSelect encodes SelectPrompt _f[2]=1, _f[14]=1");

        // 3. Emit 12 real sts2.dll scenarios (4 Shop, 4 Map, 4 Event) for Python PyTorch Golden Parity
        Player pDef, pReg, pNec, pFoo;
        RunState rsDef = MakeRun("Defect", "Overgrowth", 0, 5, 0, 60, 75, 190,
            new string[] { "StrikeDefect", "DefendDefect", "Zap", "Dualcast", "BallLightning" },
            new string[] { "CrackedCore" }, null, out pDef);
        MakeSyntheticMap(rsDef);
        RunState rsReg = MakeRun("Regent", "Overgrowth", 0, 5, 0, 62, 75, 180,
            new string[] { "StrikeRegent", "DefendRegent", "FallingStar", "Venerate" },
            new string[] { "DivineRight" }, null, out pReg);
        MakeSyntheticMap(rsReg);
        RunState rsNec = MakeRun("Necrobinder", "Overgrowth", 0, 5, 0, 55, 65, 210,
            new string[] { "StrikeNecrobinder", "DefendNecrobinder", "Unleash", "Bodyguard" },
            new string[] { "BoundPhylactery" }, null, out pNec);
        MakeSyntheticMap(rsNec);
        RunState rsFoo = MakeRun("Fool", "Overgrowth", 0, 5, 0, 58, 70, 160,
            new string[] { "StrikeFool", "DefendFool" },
            null, null, out pFoo);
        MakeSyntheticMap(rsFoo);

        using (StreamWriter sw = new StreamWriter(outPath, false, new UTF8Encoding(false)))
        {
            // 4 Shop scenarios
            var shopCases = new Tuple<string, string, Player, RunState, List<AlphaDefectMacroObs.ShopOfferItem>>[] {
                Tuple.Create("shop_ic", "IRONCLAD", pIc, rsIc, shopOffers),
                Tuple.Create("shop_sil", "SILENT", pSil, rsSil, new List<AlphaDefectMacroObs.ShopOfferItem> {
                    new AlphaDefectMacroObs.ShopOfferItem { Category = 1, Card = MkCard("BladeDance", pSil), Cost = 50, IsStocked = true, Label = "card:BLADE_DANCE" },
                    new AlphaDefectMacroObs.ShopOfferItem { Category = 4, EntryObject = new object(), Cost = 75, IsStocked = true, Label = "remove_card" }
                }),
                Tuple.Create("shop_def", "DEFECT", pDef, rsDef, new List<AlphaDefectMacroObs.ShopOfferItem> {
                    new AlphaDefectMacroObs.ShopOfferItem { Category = 1, Card = MkCard("Defragment", pDef), Cost = 80, IsStocked = true, Label = "card:DEFRAGMENT" },
                    new AlphaDefectMacroObs.ShopOfferItem { Category = 2, Relic = MkRelic("DataDisk"), Cost = 150, IsStocked = true, Label = "relic:DATA_DISK" }
                }),
                Tuple.Create("shop_nec", "NECROBINDER", pNec, rsNec, new List<AlphaDefectMacroObs.ShopOfferItem> {
                    new AlphaDefectMacroObs.ShopOfferItem { Category = 1, Card = MkCard("BlightStrike", pNec), Cost = 60, IsStocked = true, Label = "card:BLIGHT_STRIKE" },
                    new AlphaDefectMacroObs.ShopOfferItem { Category = 4, EntryObject = new object(), Cost = 75, IsStocked = true, Label = "remove_card" }
                })
            };
            foreach (var sc in shopCases)
            {
                var sess = AlphaDefectSessionManager.GetOrLoadForCharacter(sc.Item2);
                var f = AlphaDefectMacroObs.BuildShopFrame(sc.Item3, sc.Item4, sc.Item5, sess.Vocab, sess.ObsFormat);
                var r = AlphaDefectMacroEngine.EvaluateFrame(sess, f);
                Check(r.Success, sc.Item1 + " EvaluateFrame success");
                WriteFrameJson(sw, sc.Item1, sc.Item2, f, r);
            }

            // 4 Map scenarios
            var mapCases = new Tuple<string, string, Player, RunState>[] {
                Tuple.Create("map_ic", "IRONCLAD", pIc, rsIc),
                Tuple.Create("map_sil", "SILENT", pSil, rsSil),
                Tuple.Create("map_reg", "REGENT", pReg, rsReg),
                Tuple.Create("map_foo", "FOOL", pFoo, rsFoo)
            };
            foreach (var mc in mapCases)
            {
                var sess = AlphaDefectSessionManager.GetOrLoadForCharacter(mc.Item2);
                var nodes = AlphaDefectMacroObs.TravelableNodes(mc.Item4);
                var f = AlphaDefectMacroObs.BuildMapRouteFrame(mc.Item3, mc.Item4, nodes, sess.Vocab, sess.ObsFormat);
                var r = AlphaDefectMacroEngine.EvaluateFrame(sess, f);
                Check(r.Success, mc.Item1 + " EvaluateFrame success");
                WriteFrameJson(sw, mc.Item1, mc.Item2, f, r);
            }

            // 4 Event scenarios
            EventModel sbEv = Instantiate<EventModel>("MegaCrit.Sts2.Core.Models.Events.SlipperyBridge");
            var sbOpts = new List<EventOption> {
                MakeEventOption("SLIPPERY_BRIDGE.pages.INITIAL.options.HOLD_ON", false, false),
                MakeEventOption("SLIPPERY_BRIDGE.pages.INITIAL.options.OVERCOME", false, false)
            };
            EventModel trEv = Instantiate<EventModel>("MegaCrit.Sts2.Core.Models.Events.Trial");
            var trOpts = new List<EventOption> {
                MakeEventOption("TRIAL.pages.INITIAL.options.ACCEPT", false, false),
                MakeEventOption("TRIAL.pages.INITIAL.options.REJECT", false, false)
            };
            var evCases = new Tuple<string, string, Player, RunState, EventModel, List<EventOption>>[] {
                Tuple.Create("ev_ic", "IRONCLAD", pIc, rsIc, ecEv, evOpts),
                Tuple.Create("ev_sil", "SILENT", pSil, rsSil, sbEv, sbOpts),
                Tuple.Create("ev_def", "DEFECT", pDef, rsDef, trEv, trOpts),
                Tuple.Create("ev_nec", "NECROBINDER", pNec, rsNec, ecEv, evOpts)
            };
            foreach (var ec in evCases)
            {
                var sess = AlphaDefectSessionManager.GetOrLoadForCharacter(ec.Item2);
                var f = AlphaDefectMacroObs.BuildEventFrame(ec.Item3, ec.Item4, ec.Item5, ec.Item6, sess.Vocab, sess.ObsFormat);
                var r = AlphaDefectMacroEngine.EvaluateFrame(sess, f);
                Check(r.Success, ec.Item1 + " EvaluateFrame success");
                WriteFrameJson(sw, ec.Item1, ec.Item2, f, r);
            }
        }

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_harness(out_jsonl: Path) -> int:
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5251Runner.cs"
    exe_path = scratch_bin / "Test5251Runner.exe"
    rc_path = scratch_bin / "Test5251Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll",
            "netstandard.dll",
            "System.Private.CoreLib.dll",
            "System.Runtime.dll",
            "System.Collections.dll",
            "System.ComponentModel.Primitives.dll",
            "System.Console.dll",
            "System.Diagnostics.Process.dll",
            "System.IO.dll",
            "System.IO.FileSystem.dll",
            "GodotSharp.dll",
            "sts2.dll",
            "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{MOD_DIR / 'AiTeammate.dll'}")
    refs.append(f"/r:{MOD_DIR / 'Microsoft.ML.OnnxRuntime.dll'}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps(
            {
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                }
            }
        ),
        encoding="utf-8",
    )
    proc = subprocess.run([DOTNET, "exec", str(exe_path), str(out_jsonl)], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    return proc.returncode


def verify_python_parity(jsonl_path: Path) -> None:
    lines = [ln for ln in jsonl_path.read_text(encoding="utf-8").splitlines() if ln.strip()]
    check(len(lines) == 12, f"Expected 12 Shop/Map/Event golden frames, got {len(lines)}")

    nets = {}
    max_lg = 0.0
    max_val = 0.0
    top1_ok = 0

    for ln in lines:
        rec = json.loads(ln)
        ch = rec["char"]
        if ch not in nets:
            spec = CHAR_SPECS[ch]
            nets[ch], _ = load_reference_net(REF_WEIGHTS / spec["ckpt"])
        net = nets[ch]

        n_tok = int(rec["num_tokens"])
        n_cnd = int(rec["num_cands"])
        tf_stride = int(rec["tok_feats_stride"])
        cf_stride = int(rec["cand_feats_stride"])

        hdr = np.array(rec["header"], dtype=np.int64)
        ti = np.array(rec["tok_ints"], dtype=np.int64).reshape(n_tok, 5)
        tf = np.array(rec["tok_feats"], dtype=np.float32).reshape(n_tok, tf_stride)
        ci = np.array(rec["cand_ints"], dtype=np.int64).reshape(n_cnd, 5)
        cf = np.array(rec["cand_feats"], dtype=np.float32).reshape(n_cnd, cf_stride)

        tf_for_net = tf
        if tf_for_net.shape[1] < 22 and (net.cfg.obs_v27 or net.cfg.obs_v29):
            tf_for_net = np.pad(tf_for_net, ((0, 0), (0, 22 - tf_for_net.shape[1])))
        obs = Obs(
            header=hdr,
            tok_ints=ti,
            tok_feats=tf_for_net,
            tok_priv=np.zeros((n_tok, 2), dtype=np.float32),
            cand_ints=ci,
            cand_feats=cf,
        )
        b = collate_ragged(Ragged.from_obs([obs], mode=np.array([1], dtype=np.int64)), attend=False).to("cpu")
        with torch.inference_mode():
            ref_lg, ref_val = net.forward_infer(b)
            ref_lg_np = ref_lg[0, :n_cnd].cpu().numpy()
            ref_v = float(ref_val[0].cpu().item())

        cs_lg = np.array(rec["cand_logits"], dtype=np.float32)
        cs_v = float(rec["state_value"])
        lg_diff = float(np.max(np.abs(cs_lg - ref_lg_np)))
        val_diff = abs(cs_v - ref_v)
        max_lg = max(max_lg, lg_diff)
        max_val = max(max_val, val_diff)
        ok = int(np.argmax(cs_lg)) == int(np.argmax(ref_lg_np))
        if ok:
            top1_ok += 1
        check(
            ok and lg_diff < 1e-4 and val_diff < 1e-4,
            f"Golden parity {rec['id']} ({ch}): top1={ok}, logit_diff={lg_diff:.3e}, val_diff={val_diff:.3e}",
        )

    check(
        top1_ok == len(lines) and max_lg < 1e-4 and max_val < 1e-4,
        f"Overall Phase 2B parity: {top1_ok}/{len(lines)} Top-1, max_logit_diff={max_lg:.3e}, max_val_diff={max_val:.3e}",
    )


def run_godot_smoke() -> None:
    with tempfile.TemporaryDirectory() as td:
        tmp_dir = Path(td)
        summary_path = tmp_dir / "headless_runs_5251.jsonl"
        macro_dir = tmp_dir / "MacroTraces"
        battle_dir = tmp_dir / "BattleTraces"
        macro_dir.mkdir(parents=True, exist_ok=True)
        battle_dir.mkdir(parents=True, exist_ok=True)
        env = os.environ.copy()
        env["AITEAMMATE_MACRO_TRACE_DIR"] = str(macro_dir)
        env["AITEAMMATE_BATTLE_TRACE_DIR"] = str(battle_dir)
        cmd = [
            sys.executable, str(RUNNER),
            "--runs", "1", "--workers", "1", "--party-size", "2",
            "--timescale", "15", "--max-floors", "6",
            "--summary-path", str(summary_path),
        ]
        proc = subprocess.run(cmd, env=env, cwd=str(REPO), timeout=240)
        worker_logs = sorted(tmp_dir.glob("headless_batch_*.log"))
        log_text = "\n".join(p.read_text(encoding="utf-8", errors="replace") for p in worker_logs)
        if "Steamworks initialization failed!" in log_text or "Steam is running: False" in log_text:
            print("[BLOCKED] SlayTheSpire2 failed Steamworks initialization (Steam client not running in active OS user session).")
        check(proc.returncode == 0, f"Godot smoke runner exited rc={proc.returncode}")
        check("[AiTeammate][AlphaDefect] startup backend=alphadefect" in log_text,
              "Godot worker log shows startup backend=alphadefect by default")


def main() -> int:
    with_godot = "--with-godot" in sys.argv[1:]
    a_def = headless_climb_runner.parse_args(["--runs", "1"])
    a_neu = headless_climb_runner.parse_args(["--runs", "1", "--macro-backend", "neural"])
    env_def = headless_climb_runner.build_env(a_def, 1, None)
    env_neu = headless_climb_runner.build_env(a_neu, 1, None)
    check(
        env_def.get("AITEAMMATE_MACRO_BACKEND") == "alphadefect" and env_neu.get("AITEAMMATE_MACRO_BACKEND") == "neural",
        "headless_climb_runner --macro-backend defaults to alphadefect and switches to neural",
    )

    out_jsonl = REPO / "scratch" / "bin" / "test_5_251_frames.jsonl"
    try:
        out_jsonl.unlink()
    except OSError:
        pass
    rc = run_cs_harness(out_jsonl)
    check(rc == 0, f"C# Test5251Runner exited rc={rc}")
    if out_jsonl.exists():
        verify_python_parity(out_jsonl)
    else:
        check(False, "test_5_251_frames.jsonl was produced")

    if with_godot:
        run_godot_smoke()

    print(f"\n[test_5_251] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
