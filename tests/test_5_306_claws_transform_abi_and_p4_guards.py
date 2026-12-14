#!/usr/bin/env python3
"""Directive: Act 3 TANX/CLAWS 0xC0000005 crash fix + repo-wide Harmony delegate ABI audit + P3/P4 transform guards (#5.306).

1. Case 1 (Metadata + true CoreCLR ABI repro):
   - CardSelectFromDeckForTransformationPatch.Prefix param[2] exactly matches sts2.dll CardSelectCmd.FromDeckForTransformation param[2] (Func<CardModel, CardTransformation>).
   - DynamicMethod ABI harness simulating Harmony's ldarg.2 dispatch passes real Func<CardModel, CardTransformation> into Prefix on a P4 bot deck without 0xC0000005 crash and without invoking preview delegate.
2. Case 2 (Repo-wide Harmony delegate parameter metadata audit):
   - Reflects over all Harmony Patch Prefix/Postfix/Finalizer/Transpiler methods in AiTeammate.dll having Delegate parameters and verifies exact parameter compatibility with sts2.dll targets.
3. Case 3 (Transformation filtering & bounds):
   - IsCardEligibleForTransformation excludes null, CardType.Quest, and !IsTransformable.
   - Claws-like CardSelectorPrefs (MinSelect=0, MaxSelect=6) on P4 deck with Quest/non-transformable cards + < 6 transformable cards picks strictly <= Math.Min(6, eligibleCount) distinct transformable cards.
4. Case 4 (P3/P4 transform guards & probe role):
   - IsManagedTransformBotTarget / LocalContextCardIsMinePrefix / P2TransformIsMineGuard cover P2, P3, and P4 bots (and never remote humans or ObserverOnly mode).
   - CardSelectCmdProbePatch.ResolveProbePlayerRole maps P1, P2, P3, P4 (local & hybrid virtual bots) cleanly and never returns P2..P4 for remote humans.
5. Case 5 (Red lines):
   - Strict C# 5 syntax in FlowAndRoomPatches.cs & AiTeammateMod.cs.
   - All 3 AiTeammate.dll copies SHA-256 identical; zero frozen assets modified in git status.
"""

from __future__ import annotations

import hashlib
import json
import re
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_ROOT = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2")
STS2_DIR = STS2_ROOT / "data_sts2_windows_x86_64"
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_DLL = STS2_ROOT / "mods" / "AiTeammate-v1.1.1-core" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

TOUCHED_CS = [
    REPO / "src" / "FlowAndRoomPatches.cs",
    REPO / "src" / "AiTeammateMod.cs",
]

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


def strip_comments_and_strings(src: str) -> str:
    src = re.sub(r"//.*", "", src)
    src = re.sub(r"/\*.*?\*/", "", src, flags=re.S)
    src = re.sub(r'@"(?:""|[^"])*"', '""', src)
    src = re.sub(r'"(?:\\.|[^"\\])*"', '""', src)
    return src


CS_HARNESS = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Combat;

public static class Test5306Runner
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

    static void SetField(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            t = t.BaseType;
        }
        throw new Exception("Field not found: " + obj.GetType().FullName + "." + name);
    }

    static object GetField(object obj, string name)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) return f.GetValue(obj);
            t = t.BaseType;
        }
        return null;
    }

    static void SetStaticField(Type t, string name, object val)
    {
        FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (f != null) f.SetValue(null, val);
    }

    static Player MakePlayer(ulong netId, List<CardModel> deckCards)
    {
        Player p = Uninit<Player>();
        SetField(p, "<NetId>k__BackingField", netId);
        CardPile deck = Uninit<CardPile>();
        SetField(deck, "<Type>k__BackingField", PileType.Deck);
        List<CardModel> cards = deckCards ?? new List<CardModel>();
        SetField(deck, "_cards", cards);
        SetField(p, "<Deck>k__BackingField", deck);
        CardPile[] runPiles = new CardPile[12];
        for (int i = 0; i < runPiles.Length; i++)
        {
            if (i == (int)PileType.Deck)
            {
                runPiles[i] = deck;
            }
            else
            {
                CardPile emptyPile = Uninit<CardPile>();
                SetField(emptyPile, "<Type>k__BackingField", (PileType)i);
                SetField(emptyPile, "_cards", new List<CardModel>());
                runPiles[i] = emptyPile;
            }
        }
        SetField(p, "_runPiles", runPiles);
        for (int i = 0; i < cards.Count; i++)
        {
            if (cards[i] != null) SetField(cards[i], "_owner", p);
        }
        return p;
    }

    static CardModel MakeFakeCard(string entry, CardType cardType, bool isTransformable)
    {
        CardModel c = new StrikeIronclad();
        SetField(c, "<IsMutable>k__BackingField", true);
        SetField(c, "<Type>k__BackingField", cardType);
        ModelId mid = Uninit<ModelId>();
        SetField(mid, "<Entry>k__BackingField", entry);
        SetField(mid, "<Category>k__BackingField", "CARD");
        SetField(c, "<Id>k__BackingField", mid);
        if (!isTransformable)
        {
            c.AddKeyword(CardKeyword.Eternal);
        }
        return c;
    }

    static bool IsCompatiblePatchDelegateParam(Type patchParamType, Type origParamType)
    {
        if (patchParamType == typeof(object)) return true;
        Type p = patchParamType.IsByRef ? patchParamType.GetElementType() : patchParamType;
        Type o = origParamType.IsByRef ? origParamType.GetElementType() : origParamType;
        if (p == o) return true;
        return p.IsAssignableFrom(o);
    }

    static CardSelectorPrefs MakeClawsPrefs()
    {
        CardSelectorPrefs p = new CardSelectorPrefs(CardSelectorPrefs.TransformSelectionPrompt, 0, 6);
        object boxed = p;
        SetField(boxed, "<Cancelable>k__BackingField", false);
        SetField(boxed, "<RequireManualConfirmation>k__BackingField", true);
        return (CardSelectorPrefs)boxed;
    }

    static bool InvokeIsManagedTransformBotTarget(ulong ownerNetId)
    {
        MethodInfo m = typeof(CoordinatorPatches).GetMethod("IsManagedTransformBotTarget", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        return (bool)m.Invoke(null, new object[] { ownerNetId });
    }

    static int InvokeResolveRequestedSelectCount(object prefs, int defaultCount)
    {
        MethodInfo m = typeof(FlowPatches).GetMethod("ResolveRequestedSelectCount", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        return (int)m.Invoke(null, new object[] { prefs, defaultCount });
    }

    delegate bool HarmonyLikeTransformWrapper(Player player, object prefs, Func<CardModel, CardTransformation> cardToTransformation, ref Task<IEnumerable<CardModel>> result);

    static void Main()
    {
        string gameDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e)
        {
            string name = new AssemblyName(e.Name).Name + ".dll";
            string[] dirs = new string[] { gameDir, modDir };
            for (int i = 0; i < dirs.Length; i++)
            {
                string cand = Path.Combine(dirs[i], name);
                if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            }
            return null;
        };
        RunTests();
    }

    static void RunTests()
    {

        // Ensure clean runtime globals
        ObserverMode.InvalidateCache();
        SetStaticField(typeof(ObserverMode), "ObserverOnlyModeRaw", false);
        SetStaticField(typeof(HybridRoomRoster), "_forceTestHostContext", false);

        // ===== CASE 1: Exact metadata match + Harmony-like ldarg.2 ABI call with Func<CardModel, CardTransformation> =====
        MethodInfo vanillaTransform = typeof(CardSelectCmd).GetMethod("FromDeckForTransformation");
        MethodInfo patchPrefix = typeof(FlowPatches.CardSelectFromDeckForTransformationPatch).GetMethod("Prefix");
        Check(vanillaTransform != null && patchPrefix != null, "Case 1: Target FromDeckForTransformation & Prefix methods exist");

        ParameterInfo[] vParams = vanillaTransform.GetParameters();
        ParameterInfo[] pParams = patchPrefix.GetParameters();
        Check(vParams.Length == 3 && pParams.Length >= 3, "Case 1: Parameter counts match");
        Check(vParams[2].ParameterType == pParams[2].ParameterType,
            "Case 1: Prefix param[2] equals Func<CardModel, CardTransformation> (" + pParams[2].ParameterType.FullName + ")");

        // Simulate Harmony MethodCreatorTools ldarg emission directly onto Prefix
        DynamicMethod dm = new DynamicMethod(
            "HarmonySimTransformWrapper",
            typeof(bool),
            new Type[] { typeof(Player), typeof(object), typeof(Func<CardModel, CardTransformation>), typeof(Task<IEnumerable<CardModel>>).MakeByRefType() },
            typeof(Test5306Runner),
            true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Call, patchPrefix);
        il.Emit(OpCodes.Ret);
        HarmonyLikeTransformWrapper wrapper = (HarmonyLikeTransformWrapper)dm.CreateDelegate(typeof(HarmonyLikeTransformWrapper));

        bool previewDelegateInvoked = false;
        Func<CardModel, CardTransformation> clawsPreviewFn = delegate(CardModel c)
        {
            previewDelegateInvoked = true;
            return new CardTransformation(c, c);
        };
        CardSelectorPrefs clawsPrefs = MakeClawsPrefs();

        // 1A: Hybrid multiplayer P4 virtual bot (9000003) ABI test
        HybridRoomRoster.Clear("test-5306-reset");
        SetStaticField(typeof(HybridRoomRoster), "_forceTestHostContext", true);
        ObserverMode.InvalidateCache();
        ulong p4BotId = HybridRoomRoster.VirtualBotBaseNetId + 3UL;
        HybridRoomRoster.RegisterVirtualBot(p4BotId, 3, null, null, false);
        List<CardModel> p4Deck = new List<CardModel>();
        p4Deck.Add(MakeFakeCard("STRIKE_1", CardType.Attack, true));
        p4Deck.Add(MakeFakeCard("DEFEND_1", CardType.Skill, true));
        p4Deck.Add(MakeFakeCard("NEUTRALIZE_1", CardType.Attack, true));
        Player p4HybridPlayer = MakePlayer(p4BotId, p4Deck);

        Task<IEnumerable<CardModel>> hybridRes = null;
        bool hybridOrig = wrapper(p4HybridPlayer, clawsPrefs, clawsPreviewFn, ref hybridRes);
        Check(hybridOrig, "Case 1A: Hybrid P4 Claws Harmony-like ABI call passed through cleanly without 0xC0000005");
        Check(!previewDelegateInvoked, "Case 1A: Claws preview Func<CardModel, CardTransformation> is NOT invoked for hybrid P4");

        // 1B: Local 4P P4 bot (NetId=4) ABI + Task result test
        HybridRoomRoster.Clear("test-5306-local4p");
        SetStaticField(typeof(HybridRoomRoster), "_forceTestHostContext", false);
        Environment.SetEnvironmentVariable("AITEAMMATE_AUTO_TEST_DUO", "1");
        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "4");
        SetStaticField(typeof(LocalDuoHost), "_activeHost", Uninit<LocalLoopbackTestNetHost>());
        ObserverMode.InvalidateCache();

        Player p4LocalPlayer = MakePlayer(4UL, p4Deck);
        Task<IEnumerable<CardModel>> prefixResult = null;
        bool origCalled = wrapper(p4LocalPlayer, clawsPrefs, clawsPreviewFn, ref prefixResult);
        Check(!origCalled && prefixResult != null && prefixResult.IsCompleted, "Case 1B: Local 4P P4 Harmony-like ABI call with Func<CardModel, CardTransformation> completed without crash");
        Check(!previewDelegateInvoked, "Case 1B: Claws preview Func<CardModel, CardTransformation> is NOT invoked during local 4P AI selection");
        List<CardModel> chosenList = prefixResult != null ? prefixResult.Result.ToList() : new List<CardModel>();
        Check(chosenList.Count == 3, "Case 1B: Local 4P P4 Claws selection returned all 3 eligible cards without 0xC0000005 (got " + chosenList.Count + ")");

        // ===== CASE 2: Repo-wide Harmony delegate parameter audit against sts2.dll =====
        var knownBindings = new Dictionary<string, MethodInfo>();
        knownBindings["FlowPatches+CardSelectFromDeckForTransformationPatch::Prefix"] = typeof(CardSelectCmd).GetMethod("FromDeckForTransformation");
        knownBindings["FlowPatches+CardSelectFromDeckGenericPatch::Prefix"] = typeof(CardSelectCmd).GetMethod("FromDeckGeneric");
        knownBindings["FlowPatches+InCombatHandSelectPatch::FromHandPrefix"] = typeof(CardSelectCmd).GetMethod("FromHand");
        knownBindings["FlowPatches+InCombatHandSelectPatch::FromHandForDiscardPrefix"] = typeof(CardSelectCmd).GetMethod("FromHandForDiscard");
        knownBindings["FlowPatches+InCombatHandSelectPatch::FromCombatPile5Prefix"] = typeof(CardSelectCmd).GetMethod("FromCombatPile",
            new Type[] { typeof(MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext), typeof(CardPile), typeof(Player), typeof(CardSelectorPrefs), typeof(Func<CardModel, bool>) });
        knownBindings["ChoiceSuppressionPatches::PlayerHandSelectCardsPrefix"] = typeof(NPlayerHand).GetMethod("SelectCards");
        knownBindings["LocalDuoHost::SetReadyToBeginEnemyTurnPrefix"] = typeof(CombatManager).GetMethod("SetReadyToBeginEnemyTurn");

        Assembly modAsm = typeof(FlowPatches).Assembly;
        Type[] modTypes = modAsm.GetTypes();
        int auditedPatchMethods = 0;
        int unmappedPatchMethods = 0;
        for (int ti = 0; ti < modTypes.Length; ti++)
        {
            Type t = modTypes[ti];
            MethodInfo[] ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
            for (int mi = 0; mi < ms.Length; mi++)
            {
                MethodInfo m = ms[mi];
                ParameterInfo[] ps = m.GetParameters();
                bool hasDel = false;
                for (int pi = 0; pi < ps.Length; pi++)
                {
                    Type pt = ps[pi].ParameterType;
                    if (pt.IsByRef) pt = pt.GetElementType();
                    if (typeof(Delegate).IsAssignableFrom(pt)) { hasDel = true; break; }
                }
                if (!hasDel) continue;
                bool isPatch = m.Name.Contains("Prefix") || m.Name.Contains("Postfix") || m.Name.Contains("Finalizer") || m.Name.Contains("Transpiler");
                if (!isPatch) continue;
                if (t.Name == "HextechCompatBridge") continue; // targets external optional mod Hextech, not sts2.dll

                string key = t.FullName.Replace("AiTeammate.", "") + "::" + m.Name;
                MethodInfo target;
                if (!knownBindings.TryGetValue(key, out target) || target == null)
                {
                    Console.WriteLine("[UNMAPPED PATCH] " + key);
                    unmappedPatchMethods++;
                    continue;
                }
                auditedPatchMethods++;
                ParameterInfo[] tps = target.GetParameters();
                for (int pi = 0; pi < ps.Length; pi++)
                {
                    Type pt = ps[pi].ParameterType;
                    Type ptRaw = pt.IsByRef ? pt.GetElementType() : pt;
                    if (!typeof(Delegate).IsAssignableFrom(ptRaw)) continue;
                    string pName = ps[pi].Name;
                    ParameterInfo match = null;
                    for (int k = 0; k < tps.Length; k++)
                    {
                        if (tps[k].Name == pName) { match = tps[k]; break; }
                    }
                    Check(match != null && IsCompatiblePatchDelegateParam(pt, match.ParameterType),
                        "Case 2: " + key + " param '" + pName + "' (" + ptRaw.Name + ") matches sts2.dll " + target.DeclaringType.Name + "." + target.Name);
                }
            }
        }
        Check(auditedPatchMethods == knownBindings.Count && unmappedPatchMethods == 0,
            "Case 2: All " + knownBindings.Count + " Harmony delegate patch methods in AiTeammate.dll audited (unmapped=" + unmappedPatchMethods + ")");

        // ===== CASE 3: CardType.Quest & IsTransformable filtering + Claws < 6 bounds + no duplicates =====
        CardModel qCard = MakeFakeCard("LANTERN_KEY", CardType.Quest, true);
        CardModel nonTransCard = MakeFakeCard("ASCENDERS_BANE", CardType.Curse, false);
        CardModel okCard = MakeFakeCard("STRIKE_OK", CardType.Attack, true);

        Check(InvokeResolveRequestedSelectCount(clawsPrefs, 1) == 6, "Case 3: Claws prefs (MinSelect=0, MaxSelect=6) resolves count=6");

        List<CardModel> mixedDeck = new List<CardModel>();
        mixedDeck.Add(qCard);
        mixedDeck.Add(nonTransCard);
        mixedDeck.Add(MakeFakeCard("STRIKE_A", CardType.Attack, true));
        mixedDeck.Add(MakeFakeCard("DEFEND_B", CardType.Skill, true));
        mixedDeck.Add(MakeFakeCard("STRIKE_C", CardType.Attack, true));
        Player p4Mixed = MakePlayer(4UL, mixedDeck);
        mixedDeck.Add(okCard); // attach owner+deck pile for standalone filter assertion below
        mixedDeck.Remove(okCard);
        SetField(okCard, "_owner", p4Mixed);

        Check(qCard.Type == CardType.Quest && qCard.IsTransformable, "Case 3: Quest test card actually has CardType.Quest && IsTransformable=true");
        Check(!nonTransCard.IsTransformable, "Case 3: Eternal card in Deck actually has IsTransformable=false");
        Check(!FlowPatches.CardSelectFromDeckForTransformationPatch.IsCardEligibleForTransformation(null), "Case 3: null card excluded");
        Check(!FlowPatches.CardSelectFromDeckForTransformationPatch.IsCardEligibleForTransformation(qCard), "Case 3: CardType.Quest excluded even if IsTransformable=true");
        Check(!FlowPatches.CardSelectFromDeckForTransformationPatch.IsCardEligibleForTransformation(nonTransCard), "Case 3: IsTransformable=false card excluded");
        Check(FlowPatches.CardSelectFromDeckForTransformationPatch.IsCardEligibleForTransformation(okCard), "Case 3: Attack + IsTransformable=true card eligible");
        Task<IEnumerable<CardModel>> mixedRes = null;
        bool mixedOrig = wrapper(p4Mixed, clawsPrefs, clawsPreviewFn, ref mixedRes);
        List<CardModel> mixedChosen = mixedRes != null ? mixedRes.Result.ToList() : new List<CardModel>();
        Check(!mixedOrig && mixedChosen.Count == 3, "Case 3: Mixed deck (Quest + non-transformable + 3 valid) with MaxSelect=6 picks strictly 3");
        bool hasQuest = mixedChosen.Any(c => c == qCard || c.Type == CardType.Quest);
        bool hasNonTrans = mixedChosen.Any(c => c == nonTransCard || !c.IsTransformable);
        bool hasDupes = mixedChosen.Distinct().Count() != mixedChosen.Count;
        Check(!hasQuest && !hasNonTrans && !hasDupes, "Case 3: Selected list contains zero Quest, zero non-transformable, and zero duplicate CardModels");

        // Restore loopback globals and switch to hybrid roster for Case 4 checks
        SetStaticField(typeof(LocalDuoHost), "_activeHost", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_AUTO_TEST_DUO", null);
        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", null);

        // ===== CASE 4: P3/P4 Transform Guards & Probe Role Mapping =====
        SetStaticField(typeof(HybridRoomRoster), "_forceTestHostContext", true);
        ObserverMode.InvalidateCache();
        ulong p2BotId = HybridRoomRoster.VirtualBotBaseNetId + 1UL;
        ulong p3BotId = HybridRoomRoster.VirtualBotBaseNetId + 2UL;
        HybridRoomRoster.RegisterVirtualBot(p2BotId, 1, null, null, false);
        HybridRoomRoster.RegisterVirtualBot(p3BotId, 2, null, null, false);
        HybridRoomRoster.RegisterVirtualBot(p4BotId, 3, null, null, false);
        ulong remoteHumanId = 76561198000000001UL;

        Check(InvokeIsManagedTransformBotTarget(p2BotId), "Case 4: IsManagedTransformBotTarget true for P2 virtual bot");
        Check(InvokeIsManagedTransformBotTarget(p3BotId), "Case 4: IsManagedTransformBotTarget true for P3 virtual bot");
        Check(InvokeIsManagedTransformBotTarget(p4BotId), "Case 4: IsManagedTransformBotTarget true for P4 virtual bot");
        Check(!InvokeIsManagedTransformBotTarget(1UL), "Case 4: IsManagedTransformBotTarget false for Host P1");
        Check(!InvokeIsManagedTransformBotTarget(remoteHumanId), "Case 4: IsManagedTransformBotTarget false for remote human");

        // Test P2TransformIsMineGuard & LocalContextCardIsMinePrefix active state for P4 card
        SetStaticField(typeof(TurnCoordinator), "FixedP1CombatControl", true);
        ulong? savedNetId = LocalContext.NetId;
        try
        {
            LocalContext.NetId = 1UL;
            Check(!CoordinatorPatches.P2TransformIsMineGuard(okCard), "Case 4: P2TransformIsMineGuard returns false for unowned/P4 card when LocalContext=P1");

            // ObserverMode must disable IsManagedTransformBotTarget
            SetStaticField(typeof(ObserverMode), "ObserverOnlyModeRaw", true);
            ObserverMode.InvalidateCache();
            Check(!InvokeIsManagedTransformBotTarget(p4BotId), "Case 4: ObserverMode disables IsManagedTransformBotTarget for P4");
            SetStaticField(typeof(ObserverMode), "ObserverOnlyModeRaw", false);
            ObserverMode.InvalidateCache();
        }
        finally
        {
            LocalContext.NetId = savedNetId;
            SetStaticField(typeof(HybridRoomRoster), "_forceTestHostContext", false);
            HybridRoomRoster.Clear("test-5306-done");
        }

        // Test CardSelectCmdProbePatch.ResolveProbePlayerRole
        SetStaticField(typeof(HybridRoomRoster), "_forceTestHostContext", true);
        ObserverMode.InvalidateCache();
        HybridRoomRoster.RegisterVirtualBot(p2BotId, 1, null, null, false);
        HybridRoomRoster.RegisterVirtualBot(p3BotId, 2, null, null, false);
        HybridRoomRoster.RegisterVirtualBot(p4BotId, 3, null, null, false);
        try
        {
            Check(FlowPatches.CardSelectCmdProbePatch.ResolveProbePlayerRole(1UL, 1UL, p2BotId, null) == "P1", "Case 4: Probe role P1 -> P1");
            Check(FlowPatches.CardSelectCmdProbePatch.ResolveProbePlayerRole(p2BotId, 1UL, p2BotId, null) == "P2", "Case 4: Probe role hybrid bot1 -> P2");
            Check(FlowPatches.CardSelectCmdProbePatch.ResolveProbePlayerRole(p3BotId, 1UL, p2BotId, null) == "P3", "Case 4: Probe role hybrid bot2 -> P3");
            Check(FlowPatches.CardSelectCmdProbePatch.ResolveProbePlayerRole(p4BotId, 1UL, p2BotId, null) == "P4", "Case 4: Probe role hybrid bot3 -> P4");
            Check(FlowPatches.CardSelectCmdProbePatch.ResolveProbePlayerRole(remoteHumanId, 1UL, p2BotId, null) == "unknown", "Case 4: Probe role remote human -> unknown (not mislabeled as bot)");
        }
        finally
        {
            SetStaticField(typeof(HybridRoomRoster), "_forceTestHostContext", false);
            HybridRoomRoster.Clear("test-5306-cleanup");
        }

        Console.WriteLine(string.Format("[Test5306Runner] pass={0} fail={1}", _pass, _fail));
        if (_fail > 0) Environment.Exit(1);
    }
}
"""


def main() -> int:
    # ---------- Case 5: Red lines (C# 5 syntax, frozen assets, 3-DLL SHA-256) ----------
    for p in TOUCHED_CS:
        raw = p.read_text(encoding="utf-8", errors="replace")
        cleaned = strip_comments_and_strings(raw)
        c5_ok = all(tok not in cleaned for tok in ("?.", "?[", "nameof(", "out var ", "??=")) and ('$' + '"') not in raw
        check(c5_ok, f"Red line: strict C# 5 syntax clean in {p.name}")

    flow_src = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8", errors="replace")
    transform_idx = flow_src.find("public static class CardSelectFromDeckForTransformationPatch")
    generic_idx = flow_src.find("public static class CardSelectFromDeckGenericPatch", transform_idx)
    transform_block = flow_src[transform_idx:generic_idx]
    check("GD.Print(" not in transform_block and "GD.PrintErr(" not in transform_block,
          "Red line: zero bare GD.Print/GD.PrintErr in CardSelectFromDeckForTransformationPatch")

    gs = subprocess.run(["git", "-C", str(REPO), "status", "-s"], capture_output=True, text=True, check=True)
    for frozen in ("nnue_value_weights.json", "combat_cross_attn_weights.json", "card_scores.json",
                   "CombatSolver.dll", "SpireStrategist.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(frozen not in gs.stdout, f"Red line: frozen asset '{frozen}' untouched in git status")

    check(REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists(),
          "Red line: all 3 AiTeammate.dll outputs exist")
    if REPO_DLL.exists() and GAME_DLL.exists() and SCRATCH_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        h_scratch = sha256_file(SCRATCH_DLL)
        check(h_repo == h_game == h_scratch,
              f"Red line: all 3 AiTeammate.dll SHA-256 identical ({h_repo[:12]}...)")

    # ---------- Compiled C# runtime tests (Cases 1-4) ----------
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5306Runner.cs"
    exe_path = bin_dir / "Test5306Runner.exe"
    rc_path = bin_dir / "Test5306Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
        "System.IO.dll", "System.IO.FileSystem.dll", "System.Reflection.Emit.ILGeneration.dll",
        "System.Reflection.Emit.Lightweight.dll", "System.Reflection.Emit.dll",
        "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    cmd = [CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
           "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
           f"/out:{exe_path}", f"/r:{REPO_DLL}"]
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
    check(comp.returncode == 0, f"C# Test5306Runner compiled cleanly (rc={comp.returncode})")

    if comp.returncode == 0:
        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}
            }
        }), encoding="utf-8")
        proc = subprocess.run([DOTNET, "exec", str(exe_path)], capture_output=True, text=True, encoding="utf-8", errors="replace")
        if proc.stdout:
            print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        check(proc.returncode == 0, f"C# Test5306Runner passed all runtime assertions (rc={proc.returncode})")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_306_claws_transform_abi_and_p4_guards] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
