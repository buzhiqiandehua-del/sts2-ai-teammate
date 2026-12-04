#!/usr/bin/env python3
"""Directive #5.252 verification suite (Phase 2B Hotfix):
1. Shop `SHOP_REMOVAL` Inclusion & Full Candidate List:
   - `BuildShopCandidateLabels` includes ALL affordable items (card + relic + potion + `remove_card`) + `LEAVE`.
   - `BuildShopFrame` emits `Header[28]=CardShopRemovalsUsed`, `Header[29]=removalPrice`, and `ActionBuy(14)` with `F0=removalPrice, F1=4`.
   - `EvaluateShop` can select `remove_card` (`Category == 4`) when affordable.
2. `card_removal` Log Deduplication & Zero `card_remove` Spam:
   - Source audit confirms zero `RecordDecision(..., "card_remove", ...)` in `LocalDuoHost.cs` and `FlowAndRoomPatches.cs`.
   - Both P1 and P2 removal paths deduplicate per screen/fingerprint and use canonical `card_removal` with `alphadefect_onnx`.
3. P2 Model-Level Event Path & P1 Event Source Tag:
   - Source audit confirms P2 model-level path (`FlowAndRoomPatches.cs`) and P1 event path (`LocalDuoHost.cs`) wire `AlphaDefect` and record `source == "alphadefect_onnx"` without hardcoded `"situational_prior"`.
   - Runtime check verifies mapped event succeeds and unmapped co-op/OOV event triggers safe fallback.
4. Act 1 Low-HP 2P Elite Guard in `ConsensusMapVote`:
   - Act 1 + 2P + team avg HP < 0.58 (`0.40`): `ConsensusMapVote` vetoes `Elite` node when a non-Elite node exists (`act1_low_hp_elite_guard` in summary).
   - Act 1 + 2P + healthy team avg HP >= 0.58 (`0.90`): `Elite` is NOT vetoed.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
RUNNER = REPO / "scripts" / "headless_climb_runner.py"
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


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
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

public static class Test5252Runner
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

    static Player MakePlayerOnly(string charName, ulong netId, int hp, int maxHp, int gold, string[] deckCards, string[] relicNames)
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

        List<PotionModel> slots = new List<PotionModel>(3) { null, null, null };
        typeof(Player).GetField("_potionSlots", BF).SetValue(player, slots);
        return player;
    }

    static RunState MakeCoopRun(Player p1, Player p2, int actIdx, int floor)
    {
        RunState rs = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        typeof(RunState).GetField("_players", BF).SetValue(rs, new List<Player> { p1, p2 });
        ActModel[] acts = new ActModel[] {
            Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts.Overgrowth"),
            Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts.Hive"),
            Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts.Glory")
        };
        typeof(RunState).GetField("<Acts>k__BackingField", BF).SetValue(rs, acts);
        typeof(RunState).GetField("_currentActIndex", BF).SetValue(rs, actIdx);
        typeof(RunState).GetField("<AscensionLevel>k__BackingField", BF).SetValue(rs, 0);
        typeof(RunState).GetField("_visitedMapCoords", BF).SetValue(rs, new List<MapCoord>());
        typeof(RunState).GetField("_currentRooms", BF).SetValue(rs, new List<AbstractRoom>());
        typeof(RunState).GetField("_visitedEventIds", BF).SetValue(rs, new HashSet<ModelId>());
        typeof(RunState).GetField("_allCards", BF).SetValue(rs, new List<CardModel>());
        List<List<MapPointHistoryEntry>> mph = new List<List<MapPointHistoryEntry>>();
        for (int ai = 0; ai <= actIdx; ai++)
        {
            List<MapPointHistoryEntry> entries = new List<MapPointHistoryEntry>();
            if (ai == actIdx) for (int fi = 0; fi < floor; fi++) entries.Add(null);
            mph.Add(entries);
        }
        typeof(RunState).GetField("_mapPointHistory", BF).SetValue(rs, mph);
        typeof(Player).GetField("_runState", BF).SetValue(p1, rs);
        typeof(Player).GetField("_runState", BF).SetValue(p2, rs);
        return rs;
    }

    static ActMap MakeAct1MapWithElite(RunState rs)
    {
        Type mapType = _stsAsm.GetType("MegaCrit.Sts2.Core.Map.StandardActMap");
        ActMap map = (ActMap)RuntimeHelpers.GetUninitializedObject(mapType);
        MapPoint start = new MapPoint(3, 0);
        start.PointType = MapPointType.Monster;

        // Node 0: Elite (on path with rests), Node 1: RestSite (non-Elite safe path)
        MapPoint eliteNode = new MapPoint(2, 1); eliteNode.PointType = MapPointType.Elite;
        MapPoint safeNode = new MapPoint(4, 1); safeNode.PointType = MapPointType.RestSite;
        MapPoint boss = new MapPoint(3, 2); boss.PointType = MapPointType.Boss;

        start.AddChildPoint(eliteNode);
        start.AddChildPoint(safeNode);
        eliteNode.AddChildPoint(boss);
        safeNode.AddChildPoint(boss);

        foreach (FieldInfo fi in mapType.GetFields(BF))
        {
            if (fi.FieldType == typeof(MapPoint[,]))
            {
                MapPoint[,] grid = new MapPoint[7, 3];
                grid[3, 0] = start;
                grid[2, 1] = eliteNode; grid[4, 1] = safeNode;
                grid[3, 2] = boss;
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
                MapPoint[,] grid = new MapPoint[7, 3];
                grid[3, 0] = start;
                grid[2, 1] = eliteNode; grid[4, 1] = safeNode;
                grid[3, 2] = boss;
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
        return RunAll();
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
        catch { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll()
    {
        InstallTestGodotShim();
        _stsAsm = typeof(CardModel).Assembly;
        try { ModelDb.Init(); } catch { }
        OrtNativeBootstrap.EnsureInitialized();
        AlphaDefectSessionManager.ClearCache();
        Environment.SetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND", "alphadefect");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_SHOP", "1");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_MAP", "1");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_EVENT", "1");

        // 1. Shop full candidate pool + SHOP_REMOVAL inclusion & selection
        Player p1 = MakePlayerOnly("Ironclad", 1UL, 72, 80, 120,
            new string[] { "StrikeIronclad", "StrikeIronclad", "StrikeIronclad", "DefendIronclad", "Bash", "BattleTrance" },
            new string[] { "BurningBlood" });
        Player p2 = MakePlayerOnly("Silent", 2UL, 64, 70, 120,
            new string[] { "StrikeSilent", "DefendSilent", "Neutralize", "Survivor" },
            new string[] { "RingOfTheSnake" });
        RunState rs = MakeCoopRun(p1, p2, 0, 7);

        var shopOffers = new List<AlphaDefectMacroObs.ShopOfferItem> {
            new AlphaDefectMacroObs.ShopOfferItem { Category = 1, Card = MkCard("Anger", p1), Cost = 50, IsStocked = true, Label = "card:ANGER" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 2, Relic = MkRelic("Vajra"), Cost = 150, IsStocked = true, Label = "relic:VAJRA" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 3, Potion = MkPotion("BlockPotion"), Cost = 50, IsStocked = true, Label = "potion:BLOCK_POTION" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 4, EntryObject = new object(), Cost = 75, IsStocked = true, Label = "remove_card" }
        };
        List<string> labels = AlphaDefectMacroEngine.BuildShopCandidateLabels(shopOffers, p1);
        Check(labels.Count == 4 && labels.Contains("card:ANGER") && labels.Contains("potion:BLOCK_POTION")
            && labels.Contains("remove_card") && labels.Contains("LEAVE") && !labels.Contains("relic:VAJRA"),
            "BuildShopCandidateLabels includes all affordable offers (card+potion+remove_card) + LEAVE and excludes unaffordable relic");

        var sess = AlphaDefectSessionManager.GetOrLoadForCharacter("IRONCLAD");
        MacroEncodedFrame shopFrame = AlphaDefectMacroObs.BuildShopFrame(p1, rs, shopOffers, sess.Vocab, sess.ObsFormat);
        Check(shopFrame.Header[28] == 0 && shopFrame.Header[29] == 75,
            "Shop Header[28]=0, Header[29]=75 removalPrice");
        bool hasRemBuyCand = false;
        for (int ci = 0; ci < shopFrame.NumCands; ci++)
        {
            if (shopFrame.CandInts[ci * 5 + 0] == AlphaDefectMacroObs.ActionBuy
                && Math.Abs(shopFrame.CandFeats[ci * shopFrame.CandFeatsStride + 0] - 75f) < 1e-4f
                && Math.Abs(shopFrame.CandFeats[ci * shopFrame.CandFeatsStride + 1] - 4f) < 1e-4f)
            {
                hasRemBuyCand = true;
            }
        }
        Check(hasRemBuyCand, "Shop frame includes ActionBuy(14) removal candidate with F0=75, F1=4");

        // Shop with ONLY removal affordable (cards/relics expensive) -> verifies EvaluateShop can pick remove_card
        var remOnlyOffers = new List<AlphaDefectMacroObs.ShopOfferItem> {
            new AlphaDefectMacroObs.ShopOfferItem { Category = 1, Card = MkCard("StrikeIronclad", p1), Cost = 120, IsStocked = true, Label = "card:STRIKE_IRONCLAD" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 4, EntryObject = new object(), Cost = 75, IsStocked = true, Label = "remove_card" }
        };
        p1.Gold = 90;
        MacroDecisionResult remRes = AlphaDefectMacroEngine.EvaluateShop(p1, rs, remOnlyOffers);
        Check(remRes.Success && !remRes.IsSkip && remRes.ChosenIndex == 1 && remRes.ChosenLabel == "remove_card",
            "EvaluateShop selects remove_card when affordable and preferred over LEAVE (picked=" + remRes.ChosenLabel + ")");

        // 2. P1 & P2 Event evaluation (mapped succeeds, unmapped co-op falls back)
        EventModel ecEv = Instantiate<EventModel>("MegaCrit.Sts2.Core.Models.Events.EndlessConveyor");
        var evOpts = new List<EventOption> {
            MakeEventOption("ENDLESS_CONVEYOR.pages.INITIAL.options.GRAB_SOMETHING", false, false),
            MakeEventOption("ENDLESS_CONVEYOR.pages.INITIAL.options.OBSERVE_CHEF", false, false)
        };
        MacroDecisionResult p2EvRes = AlphaDefectMacroEngine.EvaluateEvent(p2, rs, ecEv, evOpts);
        Check(p2EvRes.Success && p2EvRes.ChosenIndex >= 0 && p2EvRes.ChosenIndex < evOpts.Count,
            "P2 EvaluateEvent succeeds on mapped event (chosen=" + p2EvRes.ChosenLabel + ")");

        var coopOovOpts = new List<EventOption> {
            MakeEventOption("COOP_FAKE.pages.INITIAL.options.A", false, false),
            MakeEventOption("COOP_FAKE.pages.INITIAL.options.B", false, false)
        };
        MacroDecisionResult p2Fallback = AlphaDefectMacroEngine.EvaluateEvent(p2, rs, ecEv, coopOovOpts);
        Check(!p2Fallback.Success && p2Fallback.FallbackReason.StartsWith("unmapped-coop-or-oov-event:", StringComparison.Ordinal),
            "Unmapped co-op event triggers safe fallback: " + p2Fallback.FallbackReason);

        // 3. Act 1 Low-HP 2P Elite Guard in ConsensusMapVote
        MakeAct1MapWithElite(rs);
        var nodes = AlphaDefectMacroObs.TravelableNodes(rs);
        Check(nodes.Count == 2 && nodes[0].PointType == MapPointType.Elite && nodes[1].PointType == MapPointType.RestSite,
            "Act 1 test map has [Elite, RestSite] travelable nodes");

        // Low-HP (32/80 = 0.40, 28/70 = 0.40 => avg 0.40 < 0.58) -> MUST NOT pick Elite
        typeof(Creature).GetField("_currentHp", BF).SetValue(p1.Creature, 32);
        typeof(Creature).GetField("_currentHp", BF).SetValue(p2.Creature, 28);
        string lowHpSummary;
        MacroDecisionResult lowMap = AlphaDefectMacroEngine.ConsensusMapVote(new Player[] { p1, p2 }, rs, nodes, out lowHpSummary);
        Check(lowMap.Success && nodes[lowMap.ChosenIndex].PointType != MapPointType.Elite && lowHpSummary.Contains("act1_low_hp_elite_guard"),
            "Act 1 Low-HP 2P ConsensusMapVote avoids Elite: " + lowHpSummary);

        // Healthy HP (76/80 = 0.95, 66/70 = 0.94 => avg 0.95 >= 0.58) -> guard NOT active
        typeof(Creature).GetField("_currentHp", BF).SetValue(p1.Creature, 76);
        typeof(Creature).GetField("_currentHp", BF).SetValue(p2.Creature, 66);
        string healthySummary;
        MacroDecisionResult healthyMap = AlphaDefectMacroEngine.ConsensusMapVote(new Player[] { p1, p2 }, rs, nodes, out healthySummary);
        Check(healthyMap.Success && !healthySummary.Contains("act1_low_hp_elite_guard"),
            "Act 1 Healthy 2P ConsensusMapVote does NOT trigger elite guard: " + healthySummary);

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_harness() -> int:
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5252Runner.cs"
    exe_path = scratch_bin / "Test5252Runner.exe"
    rc_path = scratch_bin / "Test5252Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.ComponentModel.Primitives.dll", "System.Console.dll",
            "System.Diagnostics.Process.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        )
    ]
    refs.append(f"/r:{MOD_DIR / 'AiTeammate.dll'}")
    refs.append(f"/r:{MOD_DIR / 'Microsoft.ML.OnnxRuntime.dll'}")
    subprocess.run(
        [CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [str(cs_path)],
        check=True,
    )
    rc_path.write_text(
        json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}),
        encoding="utf-8",
    )
    proc = subprocess.run([DOTNET, "exec", str(exe_path)], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    return proc.returncode


def check_source_wiring() -> None:
    ldh = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8", errors="replace")
    frp = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8", errors="replace")

    check('"card_remove"' not in ldh and '"card_remove"' not in frp,
          "Zero `card_remove` duplicate log strings in LocalDuoHost.cs / FlowAndRoomPatches.cs")
    check("_p1RecordedCardSelectScreens.Add(" in ldh and "RecordedRemovalFingerprints.Add(" in frp,
          "P1 and P2 card_removal logging deduplicated by screen/fingerprint")
    check('MacroTraceRecorder.RecordDecision("P1", "event_choice", candidateList, evChoiceKey, p1EvSource, evExtra);' in ldh,
          "P1 event_choice uses dynamic p1EvSource (alphadefect_onnx when AlphaDefect succeeds)")
    check('p2-model-event fallback' in frp and 'MacroTraceRecorder.RecordDecision("P" + p2.NetId, "event_choice", evCands, pickId, "alphadefect_onnx"' in frp,
          "P2 model-level event path invokes AlphaDefect and records event_choice | alphadefect_onnx")


def run_godot_smoke() -> None:
    with tempfile.TemporaryDirectory() as td:
        tmp_dir = Path(td)
        summary_path = tmp_dir / "headless_runs_5252.jsonl"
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
            "--timescale", "15", "--max-floors", "5",
            "--summary-path", str(summary_path),
        ]
        proc = subprocess.run(cmd, env=env, cwd=str(REPO), timeout=240)
        worker_logs = sorted(tmp_dir.glob("headless_batch_*.log"))
        log_text = "\n".join(p.read_text(encoding="utf-8", errors="replace") for p in worker_logs)
        if "Steamworks initialization failed!" in log_text or "Steam is running: False" in log_text:
            print("[BLOCKED] SlayTheSpire2 failed Steamworks initialization (Steam client not running in active OS user session).")
        check(proc.returncode == 0, f"Godot smoke runner exited rc={proc.returncode}")


def main() -> int:
    check_source_wiring()
    rc = run_cs_harness()
    check(rc == 0, f"C# Test5252Runner exited rc={rc}")
    if "--with-godot" in sys.argv[1:]:
        run_godot_smoke()
    print(f"\n[test_5_252] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
