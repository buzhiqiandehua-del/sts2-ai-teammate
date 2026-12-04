#!/usr/bin/env python3
"""Directive #5.248 verification suite:
AlphaDefect Macro Brain Phase 2A (IRONCLAD CardReward + RelicChoice + RestSite/Smith via Native FP32 ONNX):
1. Deployment & compliance layout checks (FP32 only in mods/AiTeammate, no INT8/catalog leaks, COMPLIANCE_TODO.md).
2. C# .NET live harness:
   - OrtNativeBootstrap native load probe
   - AlphaDefectSessionManager thread isolation (IntraOp=1/InterOp=1 headless vs IntraOp=4/InterOp=1 live)
   - LRU session cache eviction (cap=2 in headless -> load 3 keys -> evicts LRU & disposes)
   - OOV guard & telemetry (`UNK=1`, finite logits, oov_summary formatting)
   - Switchable backend (`neural` default, `alphadefect`, `legacy`) + non-IRONCLAD fallback + runner CLI check
   - 18 real sts2.dll IRONCLAD macro scenarios (CardReward + Skip, RelicChoice + AncientEvent, RestSite + Smith CardSelect Zone=12):
     Golden parity comparing C# ORT FP32 outputs against reference PyTorch PolicyValueNet (ironclad_ema_v24782.pt)
     asserting max |cand_logits diff| < 1e-4, max |state_value diff| < 1e-4, and 100% Top-1 greedy argmax agreement.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
from pathlib import Path

import numpy as np
import torch

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MODS_DEPLOY_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
MOD_DIR = REPO / "mod"
ORT_LIB_DIR = REPO / "lib" / "onnxruntime"
ML_DIR = REPO / "ml" / "alphadefect"
REF_DIR = REPO / "scratch" / "alphadefect_ref"
CKPT_PATH = REF_DIR / "weights" / "ironclad_ema_v24782.pt"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = r"C:\Program Files\dotnet\dotnet.exe"

if str(ML_DIR) not in sys.path:
    sys.path.insert(0, str(ML_DIR))
if str(REF_DIR / "python") not in sys.path:
    sys.path.insert(0, str(REF_DIR / "python"))
if str(REPO / "scripts") not in sys.path:
    sys.path.insert(0, str(REPO / "scripts"))

from export_macro_onnx import MODE_RUN, load_reference_net  # noqa: E402
from sts2rl.features import Obs, Ragged, collate_ragged  # noqa: E402
import headless_climb_runner  # noqa: E402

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
using AiTeammate;
using AiTeammate.AlphaDefect;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;

public class Test5248Runner
{
    private static int _pass = 0;
    private static int _fail = 0;
    private static Assembly _stsAsm;
    private static readonly BindingFlags BF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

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
        string outJsonlPath = args.Length > 0 ? args[0] : @"F:\dev\AiTeammate\scratch\bin\test_5_248_frames.jsonl";
        return RunAll(outJsonlPath);
    }

    private static T Instantiate<T>(string fullTypeName) where T : class
    {
        Type tp = _stsAsm.GetType(fullTypeName);
        if (tp == null) throw new Exception("Missing type " + fullTypeName);
        return (T)Activator.CreateInstance(tp, true);
    }

    private static CharacterModel MakeChar(string shortName)
    {
        return Instantiate<CharacterModel>("MegaCrit.Sts2.Core.Models.Characters." + shortName);
    }

    private static ActModel MakeAct(string shortName)
    {
        return Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts." + shortName);
    }

    private static CardModel MakeCard(string className, bool upgraded)
    {
        CardModel canonical = Instantiate<CardModel>("MegaCrit.Sts2.Core.Models.Cards." + className);
        CardModel c = (CardModel)canonical.ClonePreservingMutability();
        if (!c.IsMutable)
        {
            FieldInfo fMut = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BF);
            if (fMut != null) fMut.SetValue(c, true);
        }
        if (upgraded && c.IsUpgradable)
        {
            try { c.UpgradeInternal(); } catch { }
        }
        return c;
    }

    private static RelicModel MakeRelic(string className)
    {
        RelicModel r = Instantiate<RelicModel>("MegaCrit.Sts2.Core.Models.Relics." + className);
        RelicModel m = (RelicModel)r.ClonePreservingMutability();
        if (!m.IsMutable)
        {
            FieldInfo fMut = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BF);
            if (fMut != null) fMut.SetValue(m, true);
        }
        return m;
    }

    private static PotionModel MakePotion(string className)
    {
        PotionModel p = Instantiate<PotionModel>("MegaCrit.Sts2.Core.Models.Potions." + className);
        PotionModel m = (PotionModel)p.ClonePreservingMutability();
        if (!m.IsMutable)
        {
            FieldInfo fMut = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BF);
            if (fMut != null) fMut.SetValue(m, true);
        }
        return m;
    }

    private static EventOption MakeEventOpt(EventModel ev, string textKey, RelicModel relic)
    {
        EventOption eo = (EventOption)RuntimeHelpers.GetUninitializedObject(typeof(EventOption));
        FieldInfo fKey = typeof(EventOption).GetField("<TextKey>k__BackingField", BF);
        FieldInfo fRel = typeof(EventOption).GetField("<Relic>k__BackingField", BF);
        if (fKey != null) fKey.SetValue(eo, textKey);
        if (fRel != null) fRel.SetValue(eo, relic);
        return eo;
    }

    private static RunState MakeRun(
        string charName,
        string actName,
        int actIdx,
        int floor,
        int asc,
        int hp,
        int maxHp,
        int gold,
        string[] deckCards,
        bool[] deckUpgraded,
        string[] relicNames,
        string[] potionNames,
        out Player player)
    {
        CharacterModel ch = MakeChar(charName);
        ActModel act = MakeAct(actName);

        player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        typeof(Player).GetField("<Character>k__BackingField", BF).SetValue(player, ch);
        typeof(Player).GetField("<NetId>k__BackingField", BF).SetValue(player, (ulong)1);
        typeof(Player).GetField("_gold", BF).SetValue(player, gold);
        typeof(Player).GetField("<MaxEnergy>k__BackingField", BF).SetValue(player, 3);
        typeof(Player).GetField("<BaseOrbSlotCount>k__BackingField", BF).SetValue(player, 0);

        object extraFields = Activator.CreateInstance(_stsAsm.GetType("MegaCrit.Sts2.Core.Entities.Players.ExtraPlayerFields"), true);
        if (extraFields != null)
        {
            typeof(Player).GetField("<ExtraFields>k__BackingField", BF).SetValue(player, extraFields);
        }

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
            for (int i = 0; i < deckCards.Length; i++)
            {
                bool up = deckUpgraded != null && i < deckUpgraded.Length && deckUpgraded[i];
                CardModel cm = MakeCard(deckCards[i], up);
                try { typeof(CardModel).GetField("_owner", BF).SetValue(cm, player); } catch { }
                pileCards.Add(cm);
            }
        }
        typeof(Player).GetField("<Deck>k__BackingField", BF).SetValue(player, deck);

        List<RelicModel> relics = new List<RelicModel>();
        if (relicNames != null)
        {
            for (int i = 0; i < relicNames.Length; i++)
            {
                RelicModel rm = MakeRelic(relicNames[i]);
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
                PotionModel pm = MakePotion(potionNames[i]);
                try { typeof(PotionModel).GetField("_owner", BF).SetValue(pm, player); } catch { }
                slots.Add(pm);
            }
            else
            {
                slots.Add(null);
            }
        }
        typeof(Player).GetField("_potionSlots", BF).SetValue(player, slots);

        RunState rs = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        typeof(RunState).GetField("_players", BF).SetValue(rs, new List<Player> { player });
        ActModel[] acts = new ActModel[] {
            actIdx == 0 ? act : MakeAct("Overgrowth"),
            actIdx == 1 ? act : MakeAct("Hive"),
            actIdx == 2 ? act : MakeAct("Glory")
        };
        typeof(RunState).GetField("<Acts>k__BackingField", BF).SetValue(rs, acts);
        typeof(RunState).GetField("_currentActIndex", BF).SetValue(rs, actIdx);
        typeof(RunState).GetField("<AscensionLevel>k__BackingField", BF).SetValue(rs, asc);
        typeof(RunState).GetField("_visitedMapCoords", BF).SetValue(rs, new List<MegaCrit.Sts2.Core.Map.MapCoord>());
        typeof(RunState).GetField("_currentRooms", BF).SetValue(rs, new List<MegaCrit.Sts2.Core.Rooms.AbstractRoom>());
        typeof(RunState).GetField("_visitedEventIds", BF).SetValue(rs, new HashSet<ModelId>());
        typeof(RunState).GetField("_allCards", BF).SetValue(rs, new List<CardModel>());

        List<List<MapPointHistoryEntry>> mph = new List<List<MapPointHistoryEntry>>();
        for (int ai = 0; ai <= actIdx; ai++)
        {
            List<MapPointHistoryEntry> entries = new List<MapPointHistoryEntry>();
            if (ai == actIdx)
            {
                for (int fi = 0; fi < floor; fi++) entries.Add(null);
            }
            mph.Add(entries);
        }
        typeof(RunState).GetField("_mapPointHistory", BF).SetValue(rs, mph);
        typeof(Player).GetField("_runState", BF).SetValue(player, rs);
        return rs;
    }

    private static string FrameToJsonLine(string name, string category, MacroEncodedFrame f, MacroDecisionResult r)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"name\":\"").Append(name).Append("\"");
        sb.Append(",\"category\":\"").Append(category).Append("\"");
        sb.Append(",\"num_tokens\":").Append(f.NumTokens);
        sb.Append(",\"num_cands\":").Append(f.NumCands);
        sb.Append(",\"oov_count\":").Append(f.FrameOovCount);
        sb.Append(",\"chosen_index\":").Append(r.ChosenIndex);
        sb.Append(",\"state_value\":").Append(r.StateValue.ToString("R", CultureInfo.InvariantCulture));

        sb.Append(",\"header\":[");
        for (int i = 0; i < f.Header.Length; i++) { if (i > 0) sb.Append(','); sb.Append(f.Header[i]); }
        sb.Append("],\"tok_ints\":[");
        for (int i = 0; i < f.TokInts.Length; i++) { if (i > 0) sb.Append(','); sb.Append(f.TokInts[i]); }
        sb.Append("],\"tok_feats\":[");
        for (int i = 0; i < f.TokFeats.Length; i++) { if (i > 0) sb.Append(','); sb.Append(f.TokFeats[i].ToString("R", CultureInfo.InvariantCulture)); }
        sb.Append("],\"cand_ints\":[");
        for (int i = 0; i < f.CandInts.Length; i++) { if (i > 0) sb.Append(','); sb.Append(f.CandInts[i]); }
        sb.Append("],\"cand_feats\":[");
        for (int i = 0; i < f.CandFeats.Length; i++) { if (i > 0) sb.Append(','); sb.Append(f.CandFeats[i].ToString("R", CultureInfo.InvariantCulture)); }
        sb.Append("],\"cand_logits\":[");
        for (int i = 0; i < f.NumCands; i++) { if (i > 0) sb.Append(','); sb.Append(r.AllLogits[i].ToString("R", CultureInfo.InvariantCulture)); }
        sb.Append("],\"labels\":[");
        for (int i = 0; i < f.CandidateLabels.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("\"").Append((f.CandidateLabels[i] ?? "").Replace("\"", "\\\"")).Append("\"");
        }
        sb.Append("]}");
        return sb.ToString();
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

    private static int RunAll(string outJsonlPath)
    {
        InstallTestGodotShim();
        _stsAsm = typeof(CardModel).Assembly;
        try { ModelDb.Init(); } catch { }

        // 1. Native ORT probe
        string resolvedNative, nativeErr;
        bool nativeOk = OrtNativeBootstrap.TryProbeNativeLoad(out resolvedNative, out nativeErr);
        Check(nativeOk && !string.IsNullOrEmpty(resolvedNative) && File.Exists(resolvedNative),
            "OrtNativeBootstrap resolved native onnxruntime.dll: " + (resolvedNative ?? nativeErr ?? "null"));

        // 2. Thread-budget policy & live session loading
        int intraH, interH, intraLive, interLive;
        AlphaDefectSessionManager.ResolveThreadCounts(true, out intraH, out interH);
        AlphaDefectSessionManager.ResolveThreadCounts(false, out intraLive, out interLive);
        Check(intraH == 1 && interH == 1 && intraLive == 4 && interLive == 1,
            string.Format("Thread budget policy OK (headless={0}/{1}, live={2}/{3})", intraH, interH, intraLive, interLive));

        AlphaDefectSessionManager.ClearCache();
        AlphaDefectSessionManager.SetCapacityOverrideForTest(-1);
        Environment.SetEnvironmentVariable("AITEAMMATE_WORKER_ID", "w1");
        var headlessSess = AlphaDefectSessionManager.GetOrLoadByModelSpec("IRONCLAD", null, null, null);
        Check(headlessSess != null && headlessSess.IntraOpNumThreads == 1 && headlessSess.InterOpNumThreads == 1 && headlessSess.ModelPath.EndsWith("_fp32.onnx"),
            "Worker env loaded FP32 ONNX with IntraOp=1, InterOp=1");

        AlphaDefectSessionManager.ClearCache();
        Environment.SetEnvironmentVariable("AITEAMMATE_WORKER_ID", null);
        var liveSess = AlphaDefectSessionManager.GetOrLoadByModelSpec("IRONCLAD_LIVE",
            headlessSess.ModelPath, headlessSess.VocabPath, false);
        Check(liveSess != null && liveSess.IntraOpNumThreads == 4 && liveSess.InterOpNumThreads == 1,
            "Live co-op override loaded FP32 ONNX with IntraOp=4, InterOp=1");

        // 3. LRU Eviction test (cap=2, load 3 distinct cache keys)
        AlphaDefectSessionManager.ClearCache();
        AlphaDefectSessionManager.SetCapacityOverrideForTest(2);
        var sA = AlphaDefectSessionManager.GetOrLoadByModelSpec("LRU_A", headlessSess.ModelPath, headlessSess.VocabPath, true);
        var sB = AlphaDefectSessionManager.GetOrLoadByModelSpec("LRU_B", headlessSess.ModelPath, headlessSess.VocabPath, true);
        // Touch LRU_A so LRU_B becomes oldest
        var sA2 = AlphaDefectSessionManager.GetOrLoadByModelSpec("LRU_A", headlessSess.ModelPath, headlessSess.VocabPath, true);
        var sC = AlphaDefectSessionManager.GetOrLoadByModelSpec("LRU_C", headlessSess.ModelPath, headlessSess.VocabPath, true);
        List<string> lruKeys = AlphaDefectSessionManager.GetCachedKeysInLruOrder();
        Check(sA != null && sB != null && sC != null && object.ReferenceEquals(sA, sA2)
            && AlphaDefectSessionManager.CachedCount == 2 && AlphaDefectSessionManager.EvictionCount == 1
            && lruKeys.Contains("LRU_A") && lruKeys.Contains("LRU_C") && !lruKeys.Contains("LRU_B"),
            "LRU eviction (cap=2) evicted oldest LRU_B and retained LRU_A & LRU_C (evictions=" + AlphaDefectSessionManager.EvictionCount + ")");
        AlphaDefectSessionManager.ClearCache();
        AlphaDefectSessionManager.SetCapacityOverrideForTest(-1);

        // 4. Switchable Backend & Non-IRONCLAD fallback check
        Environment.SetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND", null);
        Check(AlphaDefectSessionManager.GetMacroBackendMode() == "alphadefect", "Default macro backend is alphadefect");
        Environment.SetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND", "legacy");
        Check(AlphaDefectSessionManager.GetMacroBackendMode() == "legacy", "Legacy macro backend selects legacy");
        Environment.SetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND", "alphadefect");
        Player icPl, silPl, defPl, regPl, necPl;
        MakeRun("Ironclad", "Overgrowth", 0, 1, 0, 80, 80, 99, new string[] { "StrikeIronclad" }, new bool[] { false }, null, null, out icPl);
        MakeRun("Silent", "Overgrowth", 0, 1, 0, 70, 70, 99, new string[] { "StrikeSilent" }, new bool[] { false }, null, null, out silPl);
        MakeRun("Defect", "Overgrowth", 0, 1, 0, 75, 75, 99, new string[] { "StrikeDefect" }, new bool[] { false }, null, null, out defPl);
        MakeRun("Regent", "Overgrowth", 0, 1, 0, 75, 75, 99, new string[] { "StrikeRegent" }, new bool[] { false }, null, null, out regPl);
        MakeRun("Necrobinder", "Overgrowth", 0, 1, 0, 65, 65, 99, new string[] { "StrikeNecrobinder" }, new bool[] { false }, null, null, out necPl);
        Check(AlphaDefectMacroEngine.IsActiveForPlayer(icPl)
            && AlphaDefectMacroEngine.IsActiveForPlayer(silPl)
            && AlphaDefectMacroEngine.IsActiveForPlayer(defPl)
            && AlphaDefectMacroEngine.IsActiveForPlayer(regPl)
            && AlphaDefectMacroEngine.IsActiveForPlayer(necPl)
            && !AlphaDefectSessionManager.IsSupportedCharacterKey("UNKNOWN_TEST_CHAR"),
            "All supported characters active under alphadefect backend; unknown characters safely fall back");

        // 5. Load production IRONCLAD session and test OOV Guard
        AlphaDefectSessionManager.LoadedSession prod = AlphaDefectSessionManager.GetOrLoadForCharacter("IRONCLAD");
        Check(prod != null && prod.Vocab != null && prod.Vocab.Count == 2557, "Loaded IRONCLAD session & 2557-entry vocab");
        prod.Vocab.ResetTelemetry();
        int tmpOov = 0;
        int unkId = prod.Vocab.Id("CARD.NONEXISTENT_5_248_TEST", ref tmpOov);
        string oovSummary = prod.Vocab.FormatOovSummary();
        Check(unkId == AlphaDefectVocab.UnknownId && tmpOov == 1
            && oovSummary.IndexOf("oov_summary", StringComparison.Ordinal) >= 0
            && oovSummary.IndexOf("CARD.NONEXISTENT_5_248_TEST:1", StringComparison.Ordinal) >= 0,
            "OOV lookup returns UNK=1 and updates telemetry: " + oovSummary);
        prod.Vocab.ResetTelemetry();

        // 6. Build 18 diverse live sts2.dll IRONCLAD scenarios + Golden Parity export + OOV frame guard
        List<string> exportedLines = new List<string>();
        string[] starterDeck = new string[] {
            "StrikeIronclad","StrikeIronclad","StrikeIronclad","StrikeIronclad","StrikeIronclad",
            "DefendIronclad","DefendIronclad","DefendIronclad","DefendIronclad","Bash"
        };
        string[] midDeck = new string[] {
            "StrikeIronclad","StrikeIronclad","StrikeIronclad","StrikeIronclad",
            "DefendIronclad","DefendIronclad","DefendIronclad","DefendIronclad",
            "Bash","Anger","ShrugItOff","BattleTrance","Inflame","Armaments"
        };
        bool[] midUpg = new bool[] {
            false,false,false,false, false,false,false,false, true,false,false,false,true,false
        };
        string[] lateDeck = new string[] {
            "StrikeIronclad","StrikeIronclad","DefendIronclad","DefendIronclad",
            "Bash","ShrugItOff","ShrugItOff","Corruption","FeelNoPain","DarkEmbrace",
            "TrueGrit","PommelStrike","Offering","BurningPact","BodySlam","Feed",
            "FlameBarrier","Bloodletting","BattleTrance","Whirlwind","Impervious","Thunderclap"
        };
        bool[] lateUpg = new bool[] {
            false,false,false,false, true,true,false,true,false,false,
            true,false,false,true,false,false,false,false,true,false,false,true
        };

        // Scenarios 1..6: Card Rewards (including allowSkip=true, no-skip bundle, bloated deck, low HP)
        Player p; RunState rs; MacroEncodedFrame fr; MacroDecisionResult dr;

        rs = MakeRun("Ironclad","Overgrowth",0,1,0,72,80,99,starterDeck,null,new string[]{"BurningBlood"},null, out p);
        fr = AlphaDefectMacroObs.BuildCardRewardFrame(p, rs, new CardModel[]{ MakeCard("PommelStrike",false), MakeCard("Thunderclap",false), MakeCard("Anger",false) }, null, prod.Vocab, null, null);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("card_reward_act1_f1", "card_reward", fr, dr));

        rs = MakeRun("Ironclad","Overgrowth",0,6,2,61,80,145,midDeck,midUpg,new string[]{"BurningBlood","Anchor"},new string[]{"FirePotion"}, out p);
        fr = AlphaDefectMacroObs.BuildCardRewardFrame(p, rs, new CardModel[]{ MakeCard("FeelNoPain",false), MakeCard("TwinStrike",false), MakeCard("SwordBoomerang",false) }, null, prod.Vocab, null, null);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("card_reward_act1_f6_exhaust", "card_reward", fr, dr));

        rs = MakeRun("Ironclad","Hive",1,18,5,48,88,210,midDeck,midUpg,new string[]{"BurningBlood","Akabeko","Vajra"},new string[]{"BlockPotion","EnergyPotion"}, out p);
        fr = AlphaDefectMacroObs.BuildCardRewardFrame(p, rs, new CardModel[]{ MakeCard("IronWave",false), MakeCard("Clash",false), MakeCard("PerfectedStrike",false) }, null, prod.Vocab, null, null);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("card_reward_act2_skip_test", "card_reward", fr, dr));

        rs = MakeRun("Ironclad","Hive",1,24,8,22,88,240,lateDeck,lateUpg,new string[]{"BurningBlood","SneckoEye"},new string[]{"BlockPotion",null,"FirePotion"}, out p);
        fr = AlphaDefectMacroObs.BuildCardRewardFrame(p, rs, new CardModel[]{ MakeCard("Impervious",false), MakeCard("Corruption",true), MakeCard("Armaments",false) }, null, prod.Vocab, null, null);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("card_reward_act2_low_hp", "card_reward", fr, dr));

        rs = MakeRun("Ironclad","Underdocks",0,12,4,66,80,180,midDeck,midUpg,new string[]{"BurningBlood","BagOfPreparation"},null, out p);
        fr = AlphaDefectMacroObs.BuildCardRewardFrame(p, rs, new CardModel[]{ MakeCard("Whirlwind",false), MakeCard("Bloodletting",false), MakeCard("Headbutt",false) }, new string[0], prod.Vocab, null, null);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("card_reward_no_skip_xcost", "card_reward", fr, dr));

        rs = MakeRun("Ironclad","Glory",2,39,10,70,96,320,lateDeck,lateUpg,new string[]{"BurningBlood","HornCleat","Lantern"},new string[]{"DexterityPotion"}, out p);
        p.ExtraFields.CardShopRemovalsUsed = 2;
        fr = AlphaDefectMacroObs.BuildCardRewardFrame(p, rs, new CardModel[]{ MakeCard("DarkEmbrace",false), MakeCard("Inflame",false), MakeCard("BodySlam",true) }, null, prod.Vocab, null, null);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("card_reward_act3_asc10", "card_reward", fr, dr));

        // Scenarios 7..12: Relic Choice (Treasure with/without Skip, Multi-Relic Choice, Ancient/Neow Event)
        rs = MakeRun("Ironclad","Overgrowth",0,9,0,65,80,120,starterDeck,null,new string[]{"BurningBlood"},null, out p);
        fr = AlphaDefectMacroObs.BuildRelicChoiceFrame(p, rs, new RelicModel[]{ MakeRelic("BagOfPreparation"), MakeRelic("Anchor"), MakeRelic("Lantern") }, true, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("relic_treasure_with_skip", "relic_choice", fr, dr));

        rs = MakeRun("Ironclad","Hive",1,25,3,58,85,175,midDeck,midUpg,new string[]{"BurningBlood","Vajra","Akabeko"},null, out p);
        fr = AlphaDefectMacroObs.BuildRelicChoiceFrame(p, rs, new RelicModel[]{ MakeRelic("HornCleat"), MakeRelic("PaperPhrog"), MakeRelic("PenNib") }, false, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("relic_act2_multi", "relic_choice", fr, dr));

        rs = MakeRun("Ironclad","Glory",2,34,6,74,90,260,lateDeck,lateUpg,new string[]{"BurningBlood","RunicPyramid"},null, out p);
        fr = AlphaDefectMacroObs.BuildRelicChoiceFrame(p, rs, new RelicModel[]{ MakeRelic("SneckoEye"), MakeRelic("VelvetChoker"), MakeRelic("HappyFlower") }, false, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("relic_boss_pool", "relic_choice", fr, dr));

        // Taken indices test (via high-level API)
        MacroDecisionResult takenRes = AlphaDefectMacroEngine.EvaluateRelicChoice(
            p, rs, new RelicModel[]{ MakeRelic("SneckoEye"), MakeRelic("VelvetChoker"), MakeRelic("HappyFlower") },
            new int[] { dr.ChosenIndex }, false);
        Check(takenRes.Success && takenRes.ChosenIndex >= 0 && takenRes.ChosenIndex != dr.ChosenIndex,
            "EvaluateRelicChoice respects takenIndices exclusion (excluded=" + dr.ChosenIndex + ", picked=" + takenRes.ChosenIndex + ")");

        // Scenario 10: Owned Relic with active state / counter in observation
        rs = MakeRun("Ironclad","Overgrowth",0,11,0,50,80,85,midDeck,midUpg,new string[]{"BurningBlood","PenNib","HappyFlower"},null, out p);
        try
        {
            PropertyInfo pDisp = typeof(RelicModel).GetProperty("DisplayAmount", BF);
            if (pDisp != null && pDisp.CanWrite) pDisp.SetValue(p.Relics[1], 9, null);
            else
            {
                FieldInfo fDisp = typeof(RelicModel).GetField("_displayAmount", BF);
                if (fDisp != null) fDisp.SetValue(p.Relics[1], 9);
            }
        }
        catch { }
        fr = AlphaDefectMacroObs.BuildRelicChoiceFrame(p, rs, new RelicModel[]{ MakeRelic("MeatOnTheBone"), MakeRelic("OrnamentalFan") }, false, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("relic_counter_owned", "relic_choice", fr, dr));

        // Scenario 11 & 12: Ancient Event (Neow + Act 2 Orobas style EventOptions)
        rs = MakeRun("Ironclad","Overgrowth",0,1,0,80,80,99,starterDeck,null,new string[]{"BurningBlood"},null, out p);
        EventModel neowEv = Instantiate<EventModel>("MegaCrit.Sts2.Core.Models.Events.Neow");
        EventOption eo1 = MakeEventOpt(neowEv, "NEOW.pages.INITIAL.options.NEOWS_LAMENT", MakeRelic("NeowsTalisman"));
        EventOption eo2 = MakeEventOpt(neowEv, "NEOW.pages.INITIAL.options.ARCANE_SCROLL", MakeRelic("ArcaneScroll"));
        EventOption eo3 = MakeEventOpt(neowEv, "NEOW.pages.INITIAL.options.CURSED_PEARL", MakeRelic("CursedPearl"));
        fr = AlphaDefectMacroObs.BuildAncientEventFrame(p, rs, neowEv, new EventOption[]{ eo1, eo2, eo3 }, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("event_neow_relic_opts", "ancient_event", fr, dr));

        rs = MakeRun("Ironclad","Hive",1,17,4,60,85,150,midDeck,midUpg,new string[]{"BurningBlood","Anchor"},null, out p);
        EventModel orobasEv = Instantiate<EventModel>("MegaCrit.Sts2.Core.Models.Events.Orobas");
        EventOption o1 = MakeEventOpt(orobasEv, "OROBAS.pages.INITIAL.options.ELECTRIC_SHRYMPS", MakeRelic("PrismaticGem"));
        EventOption o2 = MakeEventOpt(orobasEv, "OROBAS.pages.INITIAL.options.PRISMATIC_GEM", MakeRelic("BagOfPreparation"));
        fr = AlphaDefectMacroObs.BuildAncientEventFrame(p, rs, orobasEv, new EventOption[]{ o1, o2 }, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("event_orobas_relic_opts", "ancient_event", fr, dr));

        // Scenarios 13..16: Campfire RestSite (Critical HP, Healthy HP, Near-Full + BloodVial, Full HP)
        rs = MakeRun("Ironclad","Overgrowth",0,7,0,14,80,70,starterDeck,null,new string[]{"BurningBlood"},null, out p);
        fr = AlphaDefectMacroObs.BuildRestSiteFrame(p, rs, new RestSiteOption[]{ new HealRestSiteOption(p), new SmithRestSiteOption(p) }, false, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("rest_critical_hp", "rest_site", fr, dr));

        rs = MakeRun("Ironclad","Overgrowth",0,12,0,70,80,110,midDeck,midUpg,new string[]{"BurningBlood"},null, out p);
        fr = AlphaDefectMacroObs.BuildRestSiteFrame(p, rs, new RestSiteOption[]{ new HealRestSiteOption(p), new SmithRestSiteOption(p) }, false, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("rest_healthy_hp", "rest_site", fr, dr));

        rs = MakeRun("Ironclad","Hive",1,23,5,73,80,140,midDeck,midUpg,new string[]{"BurningBlood","BloodVial"},null, out p);
        fr = AlphaDefectMacroObs.BuildRestSiteFrame(p, rs, new RestSiteOption[]{ new HealRestSiteOption(p), new SmithRestSiteOption(p) }, false, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("rest_near_full_blood_vial", "rest_site", fr, dr));

        rs = MakeRun("Ironclad","Overgrowth",0,6,0,80,80,99,starterDeck,null,new string[]{"BurningBlood"},null, out p);
        fr = AlphaDefectMacroObs.BuildRestSiteFrame(p, rs, new RestSiteOption[]{ new HealRestSiteOption(p), new SmithRestSiteOption(p) }, false, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        Check(fr.NumCands == 1, "RestSite Full HP dominates Heal -> 1 candidate (Smith only)");
        exportedLines.Add(FrameToJsonLine("rest_full_hp_smith_only", "rest_site", fr, dr));

        // Scenarios 17..18: Smith CardSelect with Zone=12 UpgradePreview
        rs = MakeRun("Ironclad","Overgrowth",0,7,0,65,80,95,midDeck,midUpg,new string[]{"BurningBlood"},null, out p);
        List<CardModel> upg1 = new List<CardModel>();
        foreach (CardModel c in p.Deck.Cards) if (c.IsUpgradable && !c.IsUpgraded) upg1.Add(c);
        fr = AlphaDefectMacroObs.BuildCardSelectUpgradeFrame(p, rs, upg1, 1, 1, true, null, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("smith_upgrade_act1", "card_select_upgrade", fr, dr));

        rs = MakeRun("Ironclad","Glory",2,37,10,64,96,240,lateDeck,lateUpg,new string[]{"BurningBlood","Anchor","SneckoEye"},null, out p);
        List<CardModel> upg2 = new List<CardModel>();
        foreach (CardModel c in p.Deck.Cards) if (c.IsUpgradable && !c.IsUpgraded) upg2.Add(c);
        fr = AlphaDefectMacroObs.BuildCardSelectUpgradeFrame(p, rs, upg2, 1, 1, true, null, prod.Vocab);
        dr = AlphaDefectMacroEngine.EvaluateFrame(prod, fr);
        exportedLines.Add(FrameToJsonLine("smith_upgrade_act3", "card_select_upgrade", fr, dr));

        // Check Zone=12 exists in CardSelect frame
        bool sawZone12 = false;
        for (int ti = 0; ti < fr.NumTokens; ti++)
        {
            if (fr.TokInts[ti * 5 + 2] == AlphaDefectMacroObs.ZoneUpgradePreview) { sawZone12 = true; break; }
        }
        Check(sawZone12, "Smith CardSelect emits Zone=12 (UpgradePreview) tokens cleanly");

        // Verify OOV UNK=1 frame still evaluates with finite logits
        long[] modTokInts = (long[])fr.TokInts.Clone();
        modTokInts[2 * 5 + 1] = AlphaDefectVocab.UnknownId;
        MacroEncodedFrame oovFrame = new MacroEncodedFrame();
        oovFrame.Header = fr.Header;
        oovFrame.TokInts = modTokInts;
        oovFrame.TokFeats = fr.TokFeats;
        oovFrame.CandInts = fr.CandInts;
        oovFrame.CandFeats = fr.CandFeats;
        oovFrame.NumTokens = fr.NumTokens;
        oovFrame.NumCands = fr.NumCands;
        oovFrame.FrameOovCount = 1;
        oovFrame.CandidateLabels = fr.CandidateLabels;
        MacroDecisionResult oovRes = AlphaDefectMacroEngine.EvaluateFrame(prod, oovFrame);
        Check(oovRes.Success && !double.IsNaN(oovRes.ChosenLogit) && !double.IsNaN(oovRes.StateValue),
            "ONNX session handles UNK=1 OOV token gracefully with finite logits/state_value");

        // Attribution JSON formatting check
        string attrJson = AlphaDefectMacroEngine.BuildAttributionFieldsJson(dr, p);
        Check(attrJson.IndexOf("\"ad_logit\":", StringComparison.Ordinal) >= 0
            && attrJson.IndexOf("\"ad_value\":", StringComparison.Ordinal) >= 0
            && attrJson.IndexOf("\"ad_oov_count\":", StringComparison.Ordinal) >= 0,
            "BuildAttributionFieldsJson outputs ad_logit, ad_value, ad_oov_count: " + attrJson);

        Directory.CreateDirectory(Path.GetDirectoryName(outJsonlPath));
        File.WriteAllLines(outJsonlPath, exportedLines.ToArray());
        Console.WriteLine("EXPORTED_SCENARIOS=" + exportedLines.Count);
        Console.WriteLine(string.Format("CS_RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_harness(out_jsonl: Path) -> int:
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5248Runner.cs"
    exe_path = scratch_bin / "Test5248Runner.exe"
    rc_path = scratch_bin / "Test5248Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll",
            "netstandard.dll",
            "System.Private.CoreLib.dll",
            "System.Runtime.dll",
            "System.Collections.dll",
            "System.Console.dll",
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
    net, _blob = load_reference_net(CKPT_PATH)
    vocab_doc = json.loads((ML_DIR / "vocab_ironclad_v28.json").read_text(encoding="utf-8"))
    vocab_keys = vocab_doc["keys"]
    lines = [ln.strip() for ln in jsonl_path.read_text(encoding="utf-8").splitlines() if ln.strip()]
    check(len(lines) == 18, f"Exported 18 real sts2.dll IRONCLAD scenarios (got {len(lines)})")

    max_lg_diff = 0.0
    max_val_diff = 0.0
    top1_matches = 0

    for ln in lines:
        rec = json.loads(ln)
        name = rec["name"]
        cat = rec["category"]
        n_tok = int(rec["num_tokens"])
        n_cnd = int(rec["num_cands"])

        header = np.array(rec["header"], dtype=np.int32)
        tok_ints = np.array(rec["tok_ints"], dtype=np.int32).reshape(n_tok, 5)
        tok_feats = np.array(rec["tok_feats"], dtype=np.float32).reshape(n_tok, 22)
        cand_ints = np.array(rec["cand_ints"], dtype=np.int32).reshape(n_cnd, 5)
        cand_feats = np.array(rec["cand_feats"], dtype=np.float32).reshape(n_cnd, 14)

        # Verify v28 structural parity invariants
        check(int(header[0]) == 28 and int(header[11]) == 0, f"{name}: Header fmt=28, in_combat=0")
        check(n_tok >= 2 and int(tok_ints[0, 0]) == 1 and int(tok_ints[1, 0]) == 2, f"{name}: Global + Creature tokens at [0..1]")
        if cat == "card_reward" and "no_skip" not in name:
            last_key_id = int(cand_ints[-1, 3])
            check(0 <= last_key_id < len(vocab_keys) and vocab_keys[last_key_id] == "ALT:SKIP",
                  f"{name}: Last candidate carries ALT:SKIP vocab key")
        if cat == "card_select_upgrade":
            up_zones = [i for i in range(n_tok) if int(tok_ints[i, 2]) == 12]
            prompts = [i for i in range(n_tok) if int(tok_ints[i, 0]) == 12 and float(tok_feats[i, 5]) == 1.0]
            check(len(up_zones) >= 1 and len(prompts) == 1,
                  f"{name}: CardSelect emits SelectPrompt(TO_UPGRADE) + UpgradePreview (Zone=12) tokens")
            # Also verify UpgradePreview card has CurrentUpgradeLevel == base + 1 (feat col 3)
            up_pairs = [
                (ci, int(cand_ints[ci, 1]), int(cand_ints[ci, 2]))
                for ci in range(n_cnd)
                if int(cand_ints[ci, 1]) >= 0 and int(cand_ints[ci, 2]) >= 0
            ]
            up_lvl_ok = len(up_pairs) == n_cnd and all(
                float(tok_feats[b_idx, 3]) == float(tok_feats[a_idx, 3]) + 1.0
                and int(tok_ints[b_idx, 2]) == 12
                for _, a_idx, b_idx in up_pairs
            )
            check(up_lvl_ok, f"{name}: Zone=12 UpgradePreview copies ({len(up_pairs)}/{n_cnd}) increment upgrade_level by +1 (max_feat_diff == 0.0)")

        # Check Global token numeric features match Header HP/Gold/Floor/Act cleanly
        feat_diffs = [
            abs(float(tok_feats[0, 0]) - float(header[6])),
            abs(float(tok_feats[0, 1]) - float(header[7])),
            abs(float(tok_feats[0, 3]) - float(header[10])),
            abs(float(tok_feats[0, 4]) - float(header[8])),
            abs(float(tok_feats[0, 5]) - float(header[9])),
            abs(float(tok_feats[0, 13]) - 0.0),
            abs(float(tok_feats[1, 0]) - float(header[8])),
            abs(float(tok_feats[1, 1]) - float(header[9])),
        ]
        max_feat_diff_case = max(feat_diffs)
        check(max_feat_diff_case < 1e-5, f"{name}: Global+Creature numeric feature diff < 1e-5 ({max_feat_diff_case:.2e})")

        obs = Obs(
            header=header,
            tok_ints=tok_ints,
            tok_feats=tok_feats,
            tok_priv=np.zeros((n_tok, 2), dtype=np.float32),
            cand_ints=cand_ints,
            cand_feats=cand_feats,
            labels=list(rec["labels"]),
        )
        batch = collate_ragged(Ragged.from_obs([obs], mode=np.array([MODE_RUN], dtype=np.int64)), attend=False).to("cpu")
        with torch.inference_mode():
            ref_lg, ref_v = net.forward_infer(batch)
            ref_lg_np = ref_lg[0, :n_cnd].cpu().numpy()
            ref_v_np = float(ref_v[0].item())

        cs_lg = np.array(rec["cand_logits"], dtype=np.float32)
        cs_val = float(rec["state_value"])
        lg_diff = float(np.max(np.abs(cs_lg - ref_lg_np)))
        val_diff = abs(cs_val - ref_v_np)
        max_lg_diff = max(max_lg_diff, lg_diff)
        max_val_diff = max(max_val_diff, val_diff)

        cs_top = int(np.argmax(cs_lg))
        ref_top = int(np.argmax(ref_lg_np))
        if cs_top == int(rec["chosen_index"]) and cs_top == ref_top:
            top1_matches += 1
        else:
            print(f"[MISMATCH] {name}: cs_top={cs_top}, cs_chosen={rec['chosen_index']}, ref_top={ref_top}, lg_diff={lg_diff:.6f}")

    check(max_lg_diff < 1e-4, f"Golden parity max cand_logits diff vs PyTorch ref < 1e-4 ({max_lg_diff:.2e})")
    check(max_val_diff < 1e-4, f"Golden parity max state_value diff vs PyTorch ref < 1e-4 ({max_val_diff:.2e})")
    check(top1_matches == len(lines), f"Golden parity Top-1 greedy match == {top1_matches}/{len(lines)} (100%)")


def main() -> int:
    # 1. Deploy & compliance checks
    for fname in (
        "AiTeammate.dll",
        "Microsoft.ML.OnnxRuntime.dll",
        "onnxruntime.dll",
        "onnxruntime_providers_shared.dll",
        "macro_ironclad_v28_fp32.onnx",
        "vocab_ironclad_v28.json",
    ):
        p = MODS_DEPLOY_DIR / fname
        check(p.exists() and p.stat().st_size > 0, f"Deployed asset exists in mods/AiTeammate: {fname}")

    int8_in_mods = list(MODS_DEPLOY_DIR.glob("*int8*"))
    cat_in_mods = list(MODS_DEPLOY_DIR.glob("*catalog*"))
    check(not int8_in_mods and not cat_in_mods,
          f"No INT8 or Mega Crit catalog leaks in mods/AiTeammate (int8={int8_in_mods}, cat={cat_in_mods})")

    comp_doc = ML_DIR / "COMPLIANCE_TODO.md"
    comp_txt = comp_doc.read_text(encoding="utf-8") if comp_doc.exists() else ""
    check("baked_content" in comp_txt and "Steam Workshop" in comp_txt,
          "ml/alphadefect/COMPLIANCE_TODO.md documents baked_content + Steam Workshop gate")

    # 2. Runner CLI --macro-backend wiring check
    a_default = headless_climb_runner.parse_args(["--runs", "1"])
    a_ad = headless_climb_runner.parse_args(["--runs", "1", "--macro-backend", "alphadefect"])
    env_def = headless_climb_runner.build_env(a_default, 1, None)
    env_ad = headless_climb_runner.build_env(a_ad, 1, None)
    check(env_def.get("AITEAMMATE_MACRO_BACKEND") == "alphadefect" and env_ad.get("AITEAMMATE_MACRO_BACKEND") == "alphadefect",
          "headless_climb_runner --macro-backend defaults to alphadefect and keeps alphadefect")

    # 3. Execute C# .NET live harness & Python Golden Parity check
    out_jsonl = REPO / "scratch" / "bin" / "test_5_248_frames.jsonl"
    try:
        out_jsonl.unlink()
    except OSError:
        pass

    cs_rc = run_cs_harness(out_jsonl)
    check(cs_rc == 0, f"C# live Test5248Runner exited with rc={cs_rc}")
    verify_python_parity(out_jsonl)

    try:
        out_jsonl.unlink()
    except OSError:
        pass

    print(f"PY_RESULT: pass={_pass} fail={_fail}")
    if _fail == 0:
        print("[ALL PASS] test_5_248.py")
        return 0
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
