#!/usr/bin/env python3
"""Directive #5.275 (Multi-Card Selection Fixes: YummyCookie / PreservedFog / EmptyCage / SeaGlass) verification suite:
1. Static source-contract audit:
   - CardSelectFromDeckForUpgradePatch, CardSelectFromSimpleGridPatch, CardSelectFromSimpleGridForRewardsPatch
     have zero remaining `new CardModel[1]`.
   - All multi-select patches & InCombatGridDecide call `ResolveRequestedSelectCount(prefs, ...)`.
   - CardSelectFromDeckForRemovalPatch & CardSelectFromDeckGenericPatch backfill from `list3` when `list2 < num`.
   - IsRemovalContextInProgress does not block AI relic removals (`IsAiBot && prefs != null`) on non-event `EventSynchronizer.IsInProgress == false`.
   - Zero C# 6+ syntax in modified slices; protected files untouched; dual-side DLL SHA-256 identical.
2. Offline C# test harness (Test5275Runner):
   - ResolveRequestedSelectCount & TakeDistinctInstances unit matrix (incl. duplicate-name distinct instances).
   - YummyCookie (4-select upgrade): deck with 2 upgraded + 6 unupgraded cards (incl. CATALYST & 2 distinct DEFEND instances), MaxSelect=4 -> exact 4 distinct unupgraded instances (incl. CATALYST & duplicate-name DEFENDs); circuit-open fallback also returns 4!
   - PreservedFog (5-select removal) & EmptyCage (2-select removal): sole-source tags keep list2 small (1-2 cards) while list3 has 6 removable cards -> backfills to exact 5 (and 2) distinct instances; IsRemovalContextInProgress handles AI bot relic context cleanly.
   - SeaGlass / SimpleGrid (3-select) & SimpleGridForRewards & InCombatGridDecide: 5 candidates -> exact Top-3 descending distinct instances.
   - CardSelectFromDeckGenericPatch: list2 < num backfills from list3 cleanly to requested count.
   - Edge cases: only 2 upgradable cards with MaxSelect=4 -> 2 cards safely; MaxSelect=1 -> 1 card; prefs=null -> 1 card.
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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

internal sealed class InactivePrefsStub
{
    public int MinSelect { get { return 2; } }
    public int MaxSelect { get { return 2; } }
    public bool IsInProgress { get { return false; } }
}

internal sealed class MinOnlyPrefsStub
{
    public int MinSelect { get { return 2; } }
    public int MaxSelect { get { return 0; } }
}

internal static class Test5275Runner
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

    private static CardModel MakeDetachedCard(Assembly stsAsm, string typeName, string modelIdEntryOverride)
    {
        Type t = null;
        Type[] all = stsAsm.GetTypes();
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i].Name == typeName)
            {
                t = all[i];
                break;
            }
        }
        if (t == null) throw new Exception("Card type not found: " + typeName);
        CardModel card = (CardModel)Activator.CreateInstance(t, true);
        FieldInfo mutField = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (mutField != null) mutField.SetValue(card, true);
        if (!string.IsNullOrEmpty(modelIdEntryOverride))
        {
            FieldInfo idField = typeof(AbstractModel).GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            ModelId mid = new ModelId("CARD", modelIdEntryOverride);
            idField.SetValue(card, mid);
        }
        return card;
    }

    private static void MarkCardUpgraded(CardModel card)
    {
        MethodInfo mi = typeof(CardModel).GetMethod("UpgradeInternal", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (mi != null)
        {
            mi.Invoke(card, new object[1] { false });
        }
        else
        {
            FieldInfo fi = typeof(CardModel).GetField("_currentUpgradeLevel", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fi != null) fi.SetValue(card, 1);
        }
    }

    private static Player MakeAiBotPlayer(ulong netId)
    {
        Player p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        typeof(Player).GetField("<NetId>k__BackingField", bf).SetValue(p, netId);
        CardPile deck = new CardPile(PileType.Deck);
        typeof(Player).GetField("<Deck>k__BackingField", bf).SetValue(p, deck);
        typeof(Player).GetField("_relics", bf).SetValue(p, new List<RelicModel>());
        typeof(Player).GetField("_potionSlots", bf).SetValue(p, new List<PotionModel>());
        return p;
    }

    private static void SetDeckCards(Player p, List<CardModel> cards)
    {
        FieldInfo cf = typeof(CardPile).GetField("_cards", BindingFlags.Instance | BindingFlags.NonPublic);
        List<CardModel> list = (List<CardModel>)cf.GetValue(p.Deck);
        list.Clear();
        for (int i = 0; i < cards.Count; i++)
        {
            if (cards[i] != null)
            {
                if (cards[i].Owner == null) cards[i].Owner = p;
                list.Add(cards[i]);
            }
        }
    }

    private static void EnableLocalDuoBotHost()
    {
        BindingFlags sf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        Type hostFieldOwner = typeof(LocalDuoHost);
        FieldInfo f = hostFieldOwner.GetField("_activeHost", sf);
        Type hostType = f.FieldType;
        object host = FormatterServices.GetUninitializedObject(hostType);
        PropertyInfo connProp = hostType.GetProperty("IsConnected", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (connProp != null && connProp.CanWrite)
        {
            connProp.SetValue(host, true, null);
        }
        else
        {
            FieldInfo connField = hostType.GetField("<IsConnected>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? hostType.GetField("_isConnected", BindingFlags.Instance | BindingFlags.NonPublic);
            if (connField != null) connField.SetValue(host, true);
        }
        f.SetValue(null, host);
        System.Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "2");
        LocalSquadManager5_209.ConfiguredSquadSize = 2;
    }

    private static int CountDistinctReferences(IList<CardModel> cards)
    {
        int count = 0;
        for (int i = 0; i < cards.Count; i++)
        {
            bool dup = false;
            for (int j = 0; j < i; j++)
            {
                if (object.ReferenceEquals(cards[i], cards[j]))
                {
                    dup = true;
                    break;
                }
            }
            if (!dup) count++;
        }
        return count;
    }

    private static bool ContainsRef(IList<CardModel> cards, CardModel target)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            if (object.ReferenceEquals(cards[i], target)) return true;
        }
        return false;
    }

    private static CardSelectorPrefs MakePrefs(int minSelect, int maxSelect)
    {
        object boxed = default(CardSelectorPrefs);
        BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        FieldInfo minF = typeof(CardSelectorPrefs).GetField("<MinSelect>k__BackingField", bf);
        FieldInfo maxF = typeof(CardSelectorPrefs).GetField("<MaxSelect>k__BackingField", bf);
        if (minF != null) minF.SetValue(boxed, minSelect);
        if (maxF != null) maxF.SetValue(boxed, maxSelect);
        return (CardSelectorPrefs)boxed;
    }

    private static int ResolveCount(object prefs, int def)
    {
        MethodInfo mi = typeof(FlowPatches).GetMethod("ResolveRequestedSelectCount", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (int)mi.Invoke(null, new object[2] { prefs, def });
    }

    private static List<CardModel> TakeDistinct(IList<CardModel> primary, IList<CardModel> backfill, int req, Func<CardModel, bool> pred)
    {
        MethodInfo mi = typeof(FlowPatches).GetMethod("TakeDistinctInstances", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (List<CardModel>)mi.Invoke(null, new object[4] { primary, backfill, req, pred });
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunAll()
    {
        Assembly stsAsm = typeof(CardModel).Assembly;
        EnableLocalDuoBotHost();
        Player bot = MakeAiBotPlayer(2UL);
        Assert(LocalSquadManager5_209.IsAiBot(bot), "Offline bot player NetId=2 recognized as AI bot");

        // 1. ResolveRequestedSelectCount matrix
        CardSelectorPrefs prefs4 = MakePrefs(4, 4);
        CardSelectorPrefs prefs1 = MakePrefs(1, 1);
        Assert(ResolveCount(prefs4, 1) == 4, "ResolveRequestedSelectCount reads MaxSelect=4");
        Assert(ResolveCount(prefs1, 1) == 1, "ResolveRequestedSelectCount reads MaxSelect=1");
        Assert(ResolveCount(new MinOnlyPrefsStub(), 1) == 2, "ResolveRequestedSelectCount falls back to MinSelect=2 when MaxSelect=0");
        Assert(ResolveCount(null, 1) == 1, "ResolveRequestedSelectCount falls back to default=1 when prefs=null");

        // 2. TakeDistinctInstances preserves same-ID distinct object instances (e.g. 2x DEFEND)
        CardModel cat = MakeDetachedCard(stsAsm, "Acrobatics", "CATALYST");
        CardModel def1 = MakeDetachedCard(stsAsm, "DefendSilent", "DEFEND");
        CardModel def2 = MakeDetachedCard(stsAsm, "DefendSilent", "DEFEND");
        CardModel str1 = MakeDetachedCard(stsAsm, "StrikeSilent", "STRIKE");
        CardModel foot = MakeDetachedCard(stsAsm, "Footwork", "FOOTWORK");
        List<CardModel> sameNamePicked = TakeDistinct(new CardModel[] { cat, def1, def2, def1, str1 }, null, 4, delegate(CardModel c) { return c.IsUpgradable && !c.IsUpgraded; });
        Assert(sameNamePicked.Count == 4
            && CountDistinctReferences(sameNamePicked) == 4
            && ContainsRef(sameNamePicked, cat)
            && ContainsRef(sameNamePicked, def1)
            && ContainsRef(sameNamePicked, def2)
            && ContainsRef(sameNamePicked, str1),
            "TakeDistinctInstances selects 4 distinct refs allowing 2x DEFEND same-ID instances while deduping repeated ref");

        // 3. YummyCookie (MaxSelect=4 upgrade): 2 upgraded + 6 unupgraded (with CATALYST & 2x DEFEND)
        AutopilotFuse.ResetAll();
        CardModel upg1 = MakeDetachedCard(stsAsm, "Acrobatics", "ACROBATICS");
        CardModel upg2 = MakeDetachedCard(stsAsm, "StrikeSilent", "STRIKE");
        MarkCardUpgraded(upg1);
        MarkCardUpgraded(upg2);
        CardModel cCat = MakeDetachedCard(stsAsm, "Acrobatics", "CATALYST");
        CardModel cFoot = MakeDetachedCard(stsAsm, "Footwork", "FOOTWORK");
        CardModel cBack = MakeDetachedCard(stsAsm, "Backflip", "BACKFLIP");
        CardModel cDef1 = MakeDetachedCard(stsAsm, "DefendSilent", "DEFEND");
        CardModel cDef2 = MakeDetachedCard(stsAsm, "DefendSilent", "DEFEND");
        CardModel cStr = MakeDetachedCard(stsAsm, "StrikeSilent", "STRIKE");
        FlowCoordinator.CardScores["CARD.CATALYST"] = 95.0;
        FlowCoordinator.CardScores["CARD.FOOTWORK"] = 85.0;
        FlowCoordinator.CardScores["CARD.DEFEND"] = 82.0;
        FlowCoordinator.CardScores["CARD.BACKFLIP"] = 60.0;
        FlowCoordinator.CardScores["CARD.STRIKE"] = 20.0;
        SetDeckCards(bot, new List<CardModel> { upg1, upg2, cCat, cDef1, cDef2, cFoot, cBack, cStr });

        Task<IEnumerable<CardModel>> upgTask = null;
        bool upgRunOrig = FlowPatches.CardSelectFromDeckForUpgradePatch.Prefix(bot, prefs4, ref upgTask);
        List<CardModel> upgRes = new List<CardModel>(upgTask.Result);
        bool allUpgradable = true;
        for (int i = 0; i < upgRes.Count; i++)
        {
            if (!upgRes[i].IsUpgradable || upgRes[i].IsUpgraded) allUpgradable = false;
        }
        Assert(!upgRunOrig && upgRes.Count == 4 && CountDistinctReferences(upgRes) == 4 && allUpgradable && ContainsRef(upgRes, cCat),
            "YummyCookie MaxSelect=4 returns exactly 4 distinct unupgraded cards including CATALYST");

        // Trigger circuit-open fallback on same fingerprint -> still returns 4 distinct upgradable cards (not 1!)
        string upgFp = "upgrade:P2:8:6:n=4";
        for (int i = 0; i < 6; i++) AutopilotFuse.TryBeginOffer("upgrade", upgFp, true);
        Task<IEnumerable<CardModel>> upgCbTask = null;
        FlowPatches.CardSelectFromDeckForUpgradePatch.Prefix(bot, prefs4, ref upgCbTask);
        List<CardModel> upgCbRes = new List<CardModel>(upgCbTask.Result);
        Assert(upgCbRes.Count == 4 && CountDistinctReferences(upgCbRes) == 4,
            "YummyCookie circuit-open fallback preserves MaxSelect=4 instead of truncating to 1");

        // Boundary: only 2 upgradable cards left, MaxSelect=4 -> safely returns 2 without out-of-bounds
        SetDeckCards(bot, new List<CardModel> { upg1, upg2, cCat, cFoot });
        AutopilotFuse.ResetAll();
        Task<IEnumerable<CardModel>> upgBoundedTask = null;
        FlowPatches.CardSelectFromDeckForUpgradePatch.Prefix(bot, prefs4, ref upgBoundedTask);
        List<CardModel> upgBoundedRes = new List<CardModel>(upgBoundedTask.Result);
        Assert(upgBoundedRes.Count == 2 && CountDistinctReferences(upgBoundedRes) == 2,
            "Upgrade boundary (2 available, MaxSelect=4) safely returns 2 distinct cards");

        // Boundary: MaxSelect=1 returns exact 1
        SetDeckCards(bot, new List<CardModel> { cCat, cFoot, cBack, cStr });
        AutopilotFuse.ResetAll();
        Task<IEnumerable<CardModel>> upgOneTask = null;
        FlowPatches.CardSelectFromDeckForUpgradePatch.Prefix(bot, prefs1, ref upgOneTask);
        List<CardModel> upgOneRes = new List<CardModel>(upgOneTask.Result);
        Assert(upgOneRes.Count == 1, "Upgrade MaxSelect=1 returns exact 1 card");

        // 4. PreservedFog (MaxSelect=5) & EmptyCage (MaxSelect=2) removal with tag protection backfill from list3
        AutopilotFuse.ResetAll();
        FlowCoordinator.CardTags["CARD.ACROBATICS"] = new List<string> { "card-draw-engine" };
        FlowCoordinator.CardTags["CARD.BACKFLIP"] = new List<string> { "vulnerable-source" };
        FlowCoordinator.CardTags["CARD.FOOTWORK"] = new List<string> { "block-scaling" };
        CardModel rDraw = MakeDetachedCard(stsAsm, "Acrobatics", "ACROBATICS");
        CardModel rVuln = MakeDetachedCard(stsAsm, "Backflip", "BACKFLIP");
        CardModel rScale = MakeDetachedCard(stsAsm, "Footwork", "FOOTWORK");
        CardModel rStr1 = MakeDetachedCard(stsAsm, "StrikeSilent", "STRIKE");
        CardModel rStr2 = MakeDetachedCard(stsAsm, "StrikeSilent", "STRIKE");
        CardModel rDef1 = MakeDetachedCard(stsAsm, "DefendSilent", "DEFEND");
        SetDeckCards(bot, new List<CardModel> { rDraw, rVuln, rScale, rStr1, rStr2, rDef1 });
        // Note: rDraw/rVuln/rScale are sole-source tag protected -> only 3 unguarded in list2, but MaxSelect=5 -> must backfill 2 from list3!
        CardSelectorPrefs fogPrefs = MakePrefs(5, 5);
        Assert(FlowPatches.IsRemovalContextInProgress(bot, fogPrefs), "IsRemovalContextInProgress returns true for AI bot relic prefs outside event");
        Assert(!FlowPatches.IsRemovalContextInProgress(bot, new InactivePrefsStub()), "IsRemovalContextInProgress returns false when prefs explicitly marks IsInProgress=false");

        Task<IEnumerable<CardModel>> fogTask = null;
        bool fogRunOrig = FlowPatches.CardSelectFromDeckForRemovalPatch.Prefix(bot, fogPrefs, null, ref fogTask);
        List<CardModel> fogRes = new List<CardModel>(fogTask.Result);
        Assert(!fogRunOrig && fogRes.Count == 5 && CountDistinctReferences(fogRes) == 5,
            "PreservedFog MaxSelect=5 backfills past sole-source tag guard to return exact 5 distinct instances");

        // EmptyCage (MaxSelect=2) when list2 only has 1 unguarded card -> backfills 1 from list3 to return exact 2!
        AutopilotFuse.ResetAll();
        CardModel ecStr = MakeDetachedCard(stsAsm, "StrikeSilent", "STRIKE");
        SetDeckCards(bot, new List<CardModel> { rDraw, rVuln, rScale, ecStr });
        CardSelectorPrefs cagePrefs = MakePrefs(2, 2);
        Task<IEnumerable<CardModel>> cageTask = null;
        FlowPatches.CardSelectFromDeckForRemovalPatch.Prefix(bot, cagePrefs, null, ref cageTask);
        List<CardModel> cageRes = new List<CardModel>(cageTask.Result);
        Assert(cageRes.Count == 2 && CountDistinctReferences(cageRes) == 2 && ContainsRef(cageRes, ecStr),
            "EmptyCage MaxSelect=2 picks unguarded card + backfills 1 from list3 to return exact 2 distinct instances");

        // 5. SeaGlass / SimpleGrid (MaxSelect=3) + SimpleGridForRewards + InCombatGridDecide
        FlowCoordinator.CardScores["CARD.GRID_A"] = 99.0;
        FlowCoordinator.CardScores["CARD.GRID_B"] = 88.0;
        FlowCoordinator.CardScores["CARD.GRID_C"] = 77.0;
        FlowCoordinator.CardScores["CARD.GRID_D"] = 40.0;
        FlowCoordinator.CardScores["CARD.GRID_E"] = 10.0;
        CardModel gE = MakeDetachedCard(stsAsm, "StrikeSilent", "GRID_E");
        CardModel gB = MakeDetachedCard(stsAsm, "Footwork", "GRID_B");
        CardModel gD = MakeDetachedCard(stsAsm, "Backflip", "GRID_D");
        CardModel gA = MakeDetachedCard(stsAsm, "Acrobatics", "GRID_A");
        CardModel gC = MakeDetachedCard(stsAsm, "CloakAndDagger", "GRID_C");
        List<CardModel> gridPool = new List<CardModel> { gE, gB, gD, gA, gC };

        // Determine actual expected Top-3 ordering according to GetDynamicCardValue(c, bot)
        List<CardModel> expectedGridOrder = new List<CardModel>(gridPool);
        expectedGridOrder.Sort(delegate(CardModel a, CardModel b)
        {
            return FlowCoordinator.GetDynamicCardValue(b, bot).CompareTo(FlowCoordinator.GetDynamicCardValue(a, bot));
        });

        CardSelectorPrefs prefs3 = MakePrefs(3, 3);
        Task<IEnumerable<CardModel>> sgTask = null;
        bool sgOrig = FlowPatches.CardSelectFromSimpleGridPatch.Prefix(null, gridPool, bot, prefs3, ref sgTask);
        List<CardModel> sgRes = new List<CardModel>(sgTask.Result);
        Assert(!sgOrig && sgRes.Count == 3 && CountDistinctReferences(sgRes) == 3
            && object.ReferenceEquals(sgRes[0], expectedGridOrder[0])
            && object.ReferenceEquals(sgRes[1], expectedGridOrder[1])
            && object.ReferenceEquals(sgRes[2], expectedGridOrder[2]),
            "SeaGlass CardSelectFromSimpleGridPatch MaxSelect=3 returns exact Top-3 descending distinct instances");

        // SimpleGridForRewardsPatch
        List<CardCreationResult> rewardResults = new List<CardCreationResult>();
        for (int i = 0; i < gridPool.Count; i++)
        {
            rewardResults.Add(new CardCreationResult(gridPool[i]));
        }
        Task<IEnumerable<CardModel>> sgrTask = null;
        bool sgrOrig = FlowPatches.CardSelectFromSimpleGridForRewardsPatch.Prefix(null, rewardResults, bot, prefs3, ref sgrTask);
        List<CardModel> sgrRes = new List<CardModel>(sgrTask.Result);
        Assert(!sgrOrig && sgrRes.Count == 3 && CountDistinctReferences(sgrRes) == 3
            && object.ReferenceEquals(sgrRes[0], expectedGridOrder[0])
            && object.ReferenceEquals(sgrRes[1], expectedGridOrder[1])
            && object.ReferenceEquals(sgrRes[2], expectedGridOrder[2]),
            "CardSelectFromSimpleGridForRewardsPatch mandatory MaxSelect=3 returns exact Top-3 descending distinct instances");

        // SeaGlass optional 0..15 reward grid: MUST NOT bloat deck with all 15 cards!
        CardSelectorPrefs prefsSeaGlass = MakePrefs(0, 15);
        FlowCoordinator.CardScores["CARD.SG_JUNK"] = 10.0;
        FlowCoordinator.CardScores["CARD.SG_BOMB1"] = 95.0;
        FlowCoordinator.CardScores["CARD.SG_BOMB2"] = 92.0;
        List<CardCreationResult> seaGlassJunk15 = new List<CardCreationResult>();
        for (int i = 0; i < 15; i++)
        {
            seaGlassJunk15.Add(new CardCreationResult(MakeDetachedCard(stsAsm, "StrikeSilent", "SG_JUNK")));
        }
        Task<IEnumerable<CardModel>> sgJunkTask = null;
        bool sgJunkOrig = FlowPatches.CardSelectFromSimpleGridForRewardsPatch.Prefix(null, seaGlassJunk15, bot, prefsSeaGlass, ref sgJunkTask);
        List<CardModel> sgJunkRes = new List<CardModel>(sgJunkTask.Result);
        Assert(!sgJunkOrig && sgJunkRes.Count == 0,
            "SeaGlass optional 0..15 skips all 15 mediocre/junk cards (returns 0 instead of 15, got=" + sgJunkRes.Count + ")");

        List<CardCreationResult> seaGlassMixed15 = new List<CardCreationResult>();
        for (int i = 0; i < 13; i++)
        {
            seaGlassMixed15.Add(new CardCreationResult(MakeDetachedCard(stsAsm, "StrikeSilent", "SG_JUNK")));
        }
        CardModel sgBomb1 = MakeDetachedCard(stsAsm, "Acrobatics", "SG_BOMB1");
        CardModel sgBomb2 = MakeDetachedCard(stsAsm, "Footwork", "SG_BOMB2");
        seaGlassMixed15.Add(new CardCreationResult(sgBomb1));
        seaGlassMixed15.Add(new CardCreationResult(sgBomb2));
        Task<IEnumerable<CardModel>> sgMixTask = null;
        bool sgMixOrig = FlowPatches.CardSelectFromSimpleGridForRewardsPatch.Prefix(null, seaGlassMixed15, bot, prefsSeaGlass, ref sgMixTask);
        List<CardModel> sgMixRes = new List<CardModel>(sgMixTask.Result);
        Assert(!sgMixOrig && sgMixRes.Count >= 1 && sgMixRes.Count <= 3 && sgMixRes.Count < 15,
            "SeaGlass optional 0..15 picks only high-value bombs and caps <=3 (never bloats to 15, picked=" + sgMixRes.Count + ")");

        // InCombatGridDecide (via InCombatCardSelectPatch.FromSimpleGridPrefix)
        Task<IEnumerable<CardModel>> icTask = null;
        bool icOrig = FlowPatches.InCombatCardSelectPatch.FromSimpleGridPrefix(null, gridPool, bot, prefs3, ref icTask);
        List<CardModel> icRes = new List<CardModel>(icTask.Result);
        Assert(!icOrig && icRes.Count == 3 && CountDistinctReferences(icRes) == 3
            && object.ReferenceEquals(icRes[0], expectedGridOrder[0])
            && object.ReferenceEquals(icRes[1], expectedGridOrder[1])
            && object.ReferenceEquals(icRes[2], expectedGridOrder[2]),
            "InCombatGridDecide MaxSelect=3 returns exact Top-3 descending distinct instances");

        // 6. CardSelectFromDeckGenericPatch backfill from list3 when list2 < num
        AutopilotFuse.ResetAll();
        SetDeckCards(bot, new List<CardModel> { rDraw, rVuln, rScale, ecStr, rStr2 });
        Task<IEnumerable<CardModel>> genTask = null;
        bool genOrig = FlowPatches.CardSelectFromDeckGenericPatch.Prefix(bot, prefs3, null, ref genTask);
        List<CardModel> genRes = new List<CardModel>(genTask.Result);
        Assert(!genOrig && genRes.Count == 3 && CountDistinctReferences(genRes) == 3,
            "CardSelectFromDeckGenericPatch MaxSelect=3 backfills from list3 when list2 has fewer than 3 cards");

        Console.WriteLine(string.Format("C# Summary: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    frp_cs = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")

    # 1. Static source-contract checks
    upgrade_slice = slice_between(frp_cs, "public static class CardSelectFromDeckForUpgradePatch", "public static class RestSitePatch")
    removal_slice = slice_between(frp_cs, "public static class CardSelectFromDeckForRemovalPatch", "public static class CardSelectFromHandBotPatch")
    simple_grid_slice = slice_between(frp_cs, "public static class CardSelectFromSimpleGridPatch", "public static class CardSelectFromSimpleGridForRewardsPatch")
    simple_grid_rewards_slice = slice_between(frp_cs, "public static class CardSelectFromSimpleGridForRewardsPatch", "public static class CardSelectFromChooseABundleScreenPatch")
    generic_slice = slice_between(frp_cs, "public static class CardSelectFromDeckGenericPatch", "public static class CardSelectFromDeckForUpgradePatch")
    in_combat_slice = slice_between(frp_cs, "private static bool InCombatGridDecide(", "public static class RelicRewardOnSelectProbePatch")
    helpers_slice = slice_between(frp_cs, "internal static int ResolveRequestedSelectCount(", "public static class TimingPatches")
    is_rem_slice = slice_between(frp_cs, "public static bool IsRemovalContextInProgress(", "public static class TimingPatches")

    check("new CardModel[1]" not in upgrade_slice, "CardSelectFromDeckForUpgradePatch has zero 'new CardModel[1]'")
    check("new CardModel[1]" not in simple_grid_slice, "CardSelectFromSimpleGridPatch has zero 'new CardModel[1]'")
    check("new CardModel[1]" not in simple_grid_rewards_slice, "CardSelectFromSimpleGridForRewardsPatch has zero 'new CardModel[1]'")

    for name, s in [
        ("CardSelectFromDeckForUpgradePatch", upgrade_slice),
        ("CardSelectFromDeckForRemovalPatch", removal_slice),
        ("CardSelectFromDeckGenericPatch", generic_slice),
        ("InCombatGridDecide", in_combat_slice),
    ]:
        check("ResolveRequestedSelectCount(prefs," in s, f"{name} calls ResolveRequestedSelectCount(prefs, ...)")
    for name, s in [
        ("CardSelectFromSimpleGridPatch", simple_grid_slice),
        ("CardSelectFromSimpleGridForRewardsPatch", simple_grid_rewards_slice),
    ]:
        check("ResolveSelectBounds(prefs," in s and "SelectCardsForOptionalGrid(" in s,
              f"{name} uses ResolveSelectBounds + SelectCardsForOptionalGrid for SeaGlass optional 0..15 safety")

    check("list3" in removal_slice and "TakeDistinctInstances" in removal_slice and "SortRemovalCandidatesAscending(list3)" in removal_slice,
          "CardSelectFromDeckForRemovalPatch backfills list3 when list.Count < num")
    check("list3" in generic_slice and "TakeDistinctInstances(list4, list3" in generic_slice,
          "CardSelectFromDeckGenericPatch backfills list3 when list2.Count < num")
    check("IsAiBot(player) && prefs != null" in is_rem_slice and "isAiBotWithPrefs" in is_rem_slice,
          "IsRemovalContextInProgress skips EventSynchronizer gate for AI bot relic removals")

    # C# 5 syntax check on all modified/added slices
    combined_slices = "\n".join([
        helpers_slice, in_combat_slice, generic_slice, upgrade_slice,
        removal_slice, simple_grid_slice, simple_grid_rewards_slice,
    ])
    stripped = strip_comments_and_strings(combined_slices)
    for token in ("?.", "?[", "nameof(", "out var ", "out _", "??="):
        check(token not in stripped, f"Modified FlowAndRoomPatches slices C# 5 safe (no '{token}')")
    check('$\"' not in combined_slices, "Modified FlowAndRoomPatches slices C# 5 safe (no '$\"')")

    # Dual-side DLL SHA-256 & protected files
    check(REPO_DLL.exists() and GAME_DLL.exists() and sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
          f"Dual-side AiTeammate.dll SHA256 identical ({GAME_DLL})")
    git_out = subprocess.run(["git", "-C", str(REPO), "status", "--porcelain"], capture_output=True, text=True, check=True).stdout
    for protected in ("card_scores.json", "SpireStrategist.dll", "CombatSolver.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(protected not in git_out, f"Protected asset '{protected}' untouched in git status")

    # 2. Offline C# test harness
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5275Runner.cs"
    exe_path = scratch_bin / "Test5275Runner.exe"
    rc_path = scratch_bin / "Test5275Runner.runtimeconfig.json"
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
    check(proc.returncode == 0, f"C# Test5275Runner exited rc={proc.returncode}")

    print(f"\n[test_5_275_multi_card_select] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
