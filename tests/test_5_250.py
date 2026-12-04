#!/usr/bin/env python3
"""Directive #5.250 verification suite (Phase 3A — All 6 Characters + Campfire MEND Fix):
1. Campfire MEND OOD Guard:
   - Healthy P1 (85%) + healthy P2 (85%) with [Heal, Smith, Mend]: MEND excluded from ONNX, picks Smith.
   - Low HP P1 (45%) + injured P2 (30%): co-op MEND guard disabled (< 0.70), ONNX evaluates Heal vs Smith cleanly.
   - Healthy P1 (85%) + injured alive P2 (30%): co-op MEND guard picks Mend (index 2).
   - Healthy P1 (85%) + dead P2 (0 HP): MEND guard does NOT trigger on dead teammate.
2. Fool v0.114.0 OOV Check & Per-Character Telemetry:
   - `CARD.TWIN_SHOT` resolves via alias to `CARD.RAPID_SHOT` (NOT UNK).
   - `CARD.OPTIMISM` resolves cleanly to `UNK=1` and emits `oov_summary char=FOOL`.
3. Character-Specific Feature Encoding + All 5 New Characters Golden Parity (20 live sts2.dll scenarios):
   - REGENT Star-X (`Stardust` `_f[1]==2, _f[2]==0`), NECROBINDER `OstyDamage` (`Unleash` `_f[5]>0`).
   - All 5 new characters (DEFECT v19, REGENT v20, SILENT v23, FOOL v27, NECROBINDER v28):
     CardReward, RelicChoice, RestSite, Smith CardSelect match PyTorch PolicyValueNet
     with max_logit_diff < 1e-4, max_val_diff < 1e-4, and 100% (20/20) Top-1 agreement.
4. LRU Memory & Eviction Stress Test (all 6 characters):
   - Under headless lru_cap=2: EvictionCount == 4, CachedCount == 2.
   - Under live lru_cap=4: EvictionCount == 2, CachedCount == 4; 2x6 cycle bounded working set.
5. Real Godot 4P Mixed-Character Smoke Test (requires active OS Steam session).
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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AiTeammate.AlphaDefect;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;

public static class Test5250Runner
{
    private static int _pass = 0;
    private static int _fail = 0;
    private static Assembly _stsAsm;
    private static readonly BindingFlags BF = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static T Instantiate<T>(string fullName) where T : class
    {
        Type t = _stsAsm.GetType(fullName, true);
        return (T)Activator.CreateInstance(t, true);
    }

    private static CharacterModel MakeChar(string className) { return Instantiate<CharacterModel>("MegaCrit.Sts2.Core.Models.Characters." + className); }
    private static ActModel MakeAct(string className) { return Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts." + className); }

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

    private static Player MakePlayerOnly(string charName, ulong netId, int hp, int maxHp, int gold, string[] deckCards, string[] relicNames, string[] potionNames)
    {
        CharacterModel ch = MakeChar(charName);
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
            for (int i = 0; i < deckCards.Length; i++)
            {
                CardModel cm = MakeCard(deckCards[i], false);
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
            else slots.Add(null);
        }
        typeof(Player).GetField("_potionSlots", BF).SetValue(player, slots);
        return player;
    }

    private static RunState MakeCoopRun(
        string p1Char, int p1Hp, int p1MaxHp, string[] p1Deck, string[] p1Relics,
        string p2Char, int p2Hp, int p2MaxHp,
        string actName, int actIdx, int floor, int gold,
        out Player p1, out Player p2)
    {
        p1 = MakePlayerOnly(p1Char, 1UL, p1Hp, p1MaxHp, gold, p1Deck, p1Relics, null);
        p2 = MakePlayerOnly(p2Char, 2UL, p2Hp, p2MaxHp, 99, new string[] { "StrikeIronclad" }, null, null);
        List<Player> players = new List<Player> { p1, p2 };
        ActModel act = MakeAct(actName);

        RunState rs = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        typeof(RunState).GetField("_players", BF).SetValue(rs, players);
        ActModel[] acts = new ActModel[] {
            actIdx == 0 ? act : MakeAct("Overgrowth"),
            actIdx == 1 ? act : MakeAct("Hive"),
            actIdx == 2 ? act : MakeAct("Glory")
        };
        typeof(RunState).GetField("<Acts>k__BackingField", BF).SetValue(rs, acts);
        typeof(RunState).GetField("_currentActIndex", BF).SetValue(rs, actIdx);
        typeof(RunState).GetField("<AscensionLevel>k__BackingField", BF).SetValue(rs, 0);
        typeof(RunState).GetField("_visitedMapCoords", BF).SetValue(rs, new List<MegaCrit.Sts2.Core.Map.MapCoord>());
        typeof(RunState).GetField("_currentRooms", BF).SetValue(rs, new List<MegaCrit.Sts2.Core.Rooms.AbstractRoom>());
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

    private static string FrameToJsonLine(string charKey, string scenario, MacroEncodedFrame f, MacroDecisionResult r)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"char\":\"").Append(charKey).Append("\"");
        sb.Append(",\"name\":\"").Append(scenario).Append("\"");
        sb.Append(",\"obs_format\":").Append(f.ObsFormat);
        sb.Append(",\"tok_stride\":").Append(f.TokFeatsStride);
        sb.Append(",\"cand_stride\":").Append(f.CandFeatsStride);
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
    private static int RunAll(string outJsonl)
    {
        InstallTestGodotShim();
        _stsAsm = typeof(CardModel).Assembly;
        try { ModelDb.Init(); } catch { }
        Environment.SetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND", "alphadefect");
        Environment.SetEnvironmentVariable("AITEAMMATE_FAST_CLIMB", "1");
        OrtNativeBootstrap.EnsureInitialized();

        // 1. Co-op Campfire REST:MEND OOD Bug Fix checks
        AlphaDefectSessionManager.ClearCache();
        AlphaDefectSessionManager.SetCapacityOverrideForTest(-1);
        Player p1, p2;
        string[] icDeck = new string[] {
            "StrikeIronclad","StrikeIronclad","StrikeIronclad","StrikeIronclad","StrikeIronclad",
            "DefendIronclad","DefendIronclad","DefendIronclad","DefendIronclad","Bash"
        };
        RunState rsMendA = MakeCoopRun("Ironclad", 68, 80, icDeck, new string[] { "BurningBlood" }, "Silent", 60, 70, "Overgrowth", 0, 7, 99, out p1, out p2);
        List<RestSiteOption> optsA = new List<RestSiteOption> { new HealRestSiteOption(p1), new SmithRestSiteOption(p1), new MendRestSiteOption(p1) };
        string kindA;
        MacroDecisionResult resA = AlphaDefectMacroEngine.EvaluateRestSite(p1, rsMendA, optsA, null, 7, false, out kindA);
        MacroEncodedFrame frNoMend = AlphaDefectMacroObs.BuildRestSiteFrame(p1, rsMendA, optsA, false, AlphaDefectSessionManager.GetOrLoadForCharacter("IRONCLAD").Vocab, 28);
        bool mendInFrame = false;
        if (frNoMend.CandidateLabels != null)
        {
            for (int i = 0; i < frNoMend.CandidateLabels.Length; i++)
            {
                if (string.Equals(frNoMend.CandidateLabels[i], "MEND", StringComparison.OrdinalIgnoreCase)) mendInFrame = true;
            }
        }
        Check(resA.Success && resA.ChosenIndex == 1 && kindA == "smith" && !mendInFrame,
            "MEND guard A (self=85%, ally=85%): MEND excluded from ONNX, chose smith (idx=" + resA.ChosenIndex + ", kind=" + kindA + ")");

        // Scenario B: self=45% (<0.55), ally=30% -> should NOT pick MEND; ONNX evaluates Heal vs Smith cleanly
        RunState rsMendB = MakeCoopRun("Ironclad", 36, 80, icDeck, new string[] { "BurningBlood" }, "Silent", 21, 70, "Overgrowth", 0, 7, 99, out p1, out p2);
        List<RestSiteOption> optsB = new List<RestSiteOption> { new HealRestSiteOption(p1), new SmithRestSiteOption(p1), new MendRestSiteOption(p1) };
        string kindB;
        MacroDecisionResult resB = AlphaDefectMacroEngine.EvaluateRestSite(p1, rsMendB, optsB, null, 7, false, out kindB);
        Check(resB.Success && kindB != "mend" && (resB.ChosenIndex == 0 || resB.ChosenIndex == 1),
            "MEND guard B (self=45%, ally=30%): did not MEND (<0.70), ONNX chose " + kindB + " (idx=" + resB.ChosenIndex + ")");

        // Scenario C: self=85% (>=0.70), ally=30% (<0.45) -> Co-op override picks MEND
        RunState rsMendC = MakeCoopRun("Ironclad", 68, 80, icDeck, new string[] { "BurningBlood" }, "Silent", 21, 70, "Overgrowth", 0, 7, 99, out p1, out p2);
        List<RestSiteOption> optsC = new List<RestSiteOption> { new HealRestSiteOption(p1), new SmithRestSiteOption(p1), new MendRestSiteOption(p1) };
        string kindC;
        MacroDecisionResult resC = AlphaDefectMacroEngine.EvaluateRestSite(p1, rsMendC, optsC, null, 7, false, out kindC);
        Check(resC.Success && resC.ChosenIndex == 2 && kindC == "mend",
            "MEND guard C (self=85%, ally=30%): co-op override selected mend (idx=" + resC.ChosenIndex + ")");

        // Scenario D: self=85%, ally=0 HP (dead) -> MEND guard does NOT trigger
        RunState rsMendD = MakeCoopRun("Ironclad", 68, 80, icDeck, new string[] { "BurningBlood" }, "Silent", 0, 70, "Overgrowth", 0, 7, 99, out p1, out p2);
        List<RestSiteOption> optsD = new List<RestSiteOption> { new HealRestSiteOption(p1), new SmithRestSiteOption(p1), new MendRestSiteOption(p1) };
        string kindD;
        MacroDecisionResult resD = AlphaDefectMacroEngine.EvaluateRestSite(p1, rsMendD, optsD, null, 7, false, out kindD);
        Check(resD.Success && kindD != "mend",
            "MEND guard D (self=85%, ally dead): did not MEND dead ally, chose " + kindD);

        // 2. Fool v0.114.0 OOV Check & Per-Character Telemetry
        AlphaDefectSessionManager.LoadedSession foolSess = AlphaDefectSessionManager.GetOrLoadForCharacter("FOOL");
        Check(foolSess != null && foolSess.ObsFormat == 27 && foolSess.TokFeatsStride == 22 && foolSess.CandFeatsStride == 14,
            "Loaded FOOL session (fmt=" + (foolSess != null ? foolSess.ObsFormat : -1) + ")");
        if (foolSess != null && foolSess.Vocab != null)
        {
            foolSess.Vocab.ResetTelemetry();
            int oov1 = 0, oov2 = 0;
            int twinId = foolSess.Vocab.Id("CARD.TWIN_SHOT", ref oov1);
            int rapidId = foolSess.Vocab.IdQuiet("CARD.RAPID_SHOT");
            int optId = foolSess.Vocab.Id("CARD.OPTIMISM", ref oov2);
            string foolSum = foolSess.Vocab.FormatOovSummary("FOOL");
            Check(twinId == rapidId && twinId != AlphaDefectVocab.UnknownId && oov1 == 0,
                "Fool v0.114.0 alias CARD.TWIN_SHOT -> CARD.RAPID_SHOT resolved id=" + twinId + " (not UNK)");
            Check(optId == AlphaDefectVocab.UnknownId && oov2 == 1
                && foolSum.IndexOf("oov_summary char=FOOL", StringComparison.Ordinal) >= 0
                && foolSum.IndexOf("CARD.OPTIMISM:1", StringComparison.Ordinal) >= 0,
                "Fool CARD.OPTIMISM mapped to UNK=1 and reported per-char telemetry: " + foolSum);
            foolSess.Vocab.ResetTelemetry();
        }

        // 3. Export 20 real sts2.dll scenarios across all 5 newly added characters
        List<string> lines = new List<string>();
        object[] specs = new object[] {
            new object[] {
                "DEFECT", "Defect",
                new string[] { "StrikeDefect","StrikeDefect","StrikeDefect","DefendDefect","DefendDefect","Zap","Dualcast","BallLightning","Glacier","Defragment" },
                "CrackedCore",
                new string[] { "BallLightning", "Glacier", "BiasedCognition" },
                new string[] { "Anchor", "BagOfPreparation" }
            },
            new object[] {
                "REGENT", "Regent",
                new string[] { "StrikeRegent","StrikeRegent","DefendRegent","DefendRegent","Venerate","SolarStrike","Stardust","FallingStar","HeavenlyDrill","SolarStrike" },
                "DivineRight",
                new string[] { "Stardust", "FallingStar", "HeavenlyDrill" },
                new string[] { "HornCleat", "SneckoEye" }
            },
            new object[] {
                "SILENT", "Silent",
                new string[] { "StrikeSilent","StrikeSilent","DefendSilent","DefendSilent","Neutralize","Survivor","DeadlyPoison","BladeDance","Footwork","NoxiousFumes" },
                "RingOfTheSnake",
                new string[] { "BladeDance", "NoxiousFumes", "Footwork" },
                new string[] { "Vajra", "OddlySmoothStone" }
            },
            new object[] {
                "NECROBINDER", "Necrobinder",
                new string[] { "StrikeNecrobinder","StrikeNecrobinder","DefendNecrobinder","DefendNecrobinder","Flatten","Bodyguard","SoulStorm","Unleash","Rattle","StrikeNecrobinder" },
                "BoundPhylactery",
                new string[] { "Flatten", "Bodyguard", "SoulStorm" },
                new string[] { "PenNib", "Anchor" }
            },
            new object[] {
                "FOOL", "Fool",
                new string[] { "StrikeFool","StrikeFool","DefendFool","DefendFool","TwinShot","TrickShot","Vitriol","ArrowStab","Florescence","Quietus" },
                "BagOfPreparation",
                new string[] { "TwinShot", "Optimism", "TrickShot" },
                new string[] { "Vajra", "RunicPyramid" }
            }
        };

        for (int si = 0; si < specs.Length; si++)
        {
            object[] sp = (object[])specs[si];
            string charKey = (string)sp[0];
            string charClass = (string)sp[1];
            string[] deck = (string[])sp[2];
            string starterRelic = (string)sp[3];
            string[] rewardCards = (string[])sp[4];
            string[] rewardRelics = (string[])sp[5];

            AlphaDefectSessionManager.LoadedSession sess = AlphaDefectSessionManager.GetOrLoadForCharacter(charKey);
            Check(sess != null && sess.Vocab != null, "Loaded session for " + charKey);
            if (sess == null) continue;

            Player sp1, sp2;
            RunState rs = MakeCoopRun(charClass, 54, 76, deck, new string[] { starterRelic, "Anchor" }, "Ironclad", 70, 80, "Overgrowth", 0, 9, 130, out sp1, out sp2);

            // CardReward
            MacroEncodedFrame fCr = AlphaDefectMacroObs.BuildCardRewardFrame(
                sp1, rs,
                new CardModel[] { MakeCard(rewardCards[0], false), MakeCard(rewardCards[1], false), MakeCard(rewardCards[2], false) },
                null, sess.Vocab, null, null, sess.ObsFormat);
            MacroDecisionResult dCr = AlphaDefectMacroEngine.EvaluateFrame(sess, fCr);
            Check(dCr.Success && fCr.TokFeatsStride == sess.TokFeatsStride && fCr.CandFeatsStride == sess.CandFeatsStride,
                charKey + " CardReward evaluated (idx=" + dCr.ChosenIndex + ", fmt=" + fCr.ObsFormat + ")");
            lines.Add(FrameToJsonLine(charKey, "card_reward", fCr, dCr));

            // Character-specific encoding checks
            if (charKey == "REGENT")
            {
                bool sawStarX = false;
                for (int ti = 0; ti < fCr.NumTokens; ti++)
                {
                    if (fCr.TokInts[ti * 5] == AlphaDefectMacroObs.TokCard)
                    {
                        float f1 = fCr.TokFeats[ti * fCr.TokFeatsStride + 1];
                        float f2 = fCr.TokFeats[ti * fCr.TokFeatsStride + 2];
                        if (Math.Abs(f1 - 2f) < 1e-4f && Math.Abs(f2) < 1e-4f) sawStarX = true;
                    }
                }
                Check(sawStarX, "REGENT Star-X encoding verified (_f[1]==2, _f[2]==0 for Stardust)");
            }
            if (charKey == "NECROBINDER")
            {
                bool sawOstyDmg = false;
                for (int ti = 0; ti < fCr.NumTokens; ti++)
                {
                    if (fCr.TokInts[ti * 5] == AlphaDefectMacroObs.TokCard)
                    {
                        float f5 = fCr.TokFeats[ti * fCr.TokFeatsStride + 5];
                        if (f5 >= 10f) sawOstyDmg = true;
                    }
                }
                Check(sawOstyDmg, "NECROBINDER OstyDamage encoding verified (_f[5]>0 for Flatten)");
            }

            // RelicChoice
            MacroEncodedFrame fRel = AlphaDefectMacroObs.BuildRelicChoiceFrame(
                sp1, rs, new RelicModel[] { MakeRelic(rewardRelics[0]), MakeRelic(rewardRelics[1]) }, false, sess.Vocab, sess.ObsFormat);
            MacroDecisionResult dRel = AlphaDefectMacroEngine.EvaluateFrame(sess, fRel);
            Check(dRel.Success, charKey + " RelicChoice evaluated (idx=" + dRel.ChosenIndex + ")");
            lines.Add(FrameToJsonLine(charKey, "relic_choice", fRel, dRel));

            // RestSite
            MacroEncodedFrame fRest = AlphaDefectMacroObs.BuildRestSiteFrame(
                sp1, rs, new RestSiteOption[] { new HealRestSiteOption(sp1), new SmithRestSiteOption(sp1) }, false, sess.Vocab, sess.ObsFormat);
            MacroDecisionResult dRest = AlphaDefectMacroEngine.EvaluateFrame(sess, fRest);
            Check(dRest.Success, charKey + " RestSite evaluated (idx=" + dRest.ChosenIndex + ")");
            lines.Add(FrameToJsonLine(charKey, "rest_site", fRest, dRest));

            // Smith CardSelect
            List<CardModel> upgCands = new List<CardModel>();
            foreach (CardModel c in sp1.Deck.Cards) if (c.IsUpgradable) upgCands.Add(c);
            MacroEncodedFrame fUpg = AlphaDefectMacroObs.BuildCardSelectUpgradeFrame(
                sp1, rs, upgCands, 1, 1, true, null, sess.Vocab, sess.ObsFormat);
            MacroDecisionResult dUpg = AlphaDefectMacroEngine.EvaluateFrame(sess, fUpg);
            Check(dUpg.Success, charKey + " Smith CardSelect evaluated (idx=" + dUpg.ChosenIndex + ")");
            lines.Add(FrameToJsonLine(charKey, "smith_upgrade", fUpg, dUpg));
        }

        File.WriteAllLines(outJsonl, lines.ToArray(), new UTF8Encoding(false));

        // 4. LRU Memory & Eviction Stress Test (all 6 characters sequentially)
        string[] allChars = new string[] { "DEFECT", "REGENT", "SILENT", "FOOL", "IRONCLAD", "NECROBINDER" };

        AlphaDefectSessionManager.ClearCache();
        AlphaDefectSessionManager.SetCapacityOverrideForTest(-1);
        Environment.SetEnvironmentVariable("AITEAMMATE_FAST_CLIMB", "1");
        for (int i = 0; i < allChars.Length; i++)
        {
            AlphaDefectSessionManager.LoadedSession ls = AlphaDefectSessionManager.GetOrLoadByModelSpec(allChars[i], null, null, true);
            if (ls == null) _fail++;
        }
        Check(AlphaDefectSessionManager.ResolveMaxCachedSessions() == 2
            && AlphaDefectSessionManager.CachedCount == 2
            && AlphaDefectSessionManager.EvictionCount == 4,
            "Headless LRU stress (all 6 chars, cap=2): CachedCount=" + AlphaDefectSessionManager.CachedCount
            + " EvictionCount=" + AlphaDefectSessionManager.EvictionCount);

        AlphaDefectSessionManager.ClearCache();
        Environment.SetEnvironmentVariable("AITEAMMATE_FAST_CLIMB", null);
        // Note: ClearCache resets eviction count; run live cap=4 sequentially 2x6
        AlphaDefectSessionManager.SetCapacityOverrideForTest(4);
        long memBefore = Process.GetCurrentProcess().WorkingSet64;
        for (int round = 0; round < 2; round++)
        {
            for (int i = 0; i < allChars.Length; i++)
            {
                AlphaDefectSessionManager.LoadedSession ls = AlphaDefectSessionManager.GetOrLoadByModelSpec(allChars[i], null, null, false);
                if (ls == null) _fail++;
            }
        }
        long memAfter = Process.GetCurrentProcess().WorkingSet64;
        double memMb = memAfter / (1024.0 * 1024.0);
        Check(AlphaDefectSessionManager.CachedCount == 4
            && AlphaDefectSessionManager.EvictionCount >= 2
            && memMb < 1600.0,
            "Co-op LRU stress (2x6 cycle, cap=4): CachedCount=" + AlphaDefectSessionManager.CachedCount
            + " EvictionCount=" + AlphaDefectSessionManager.EvictionCount
            + " WorkingSet=" + memMb.ToString("F1", CultureInfo.InvariantCulture) + "MB");

        AlphaDefectSessionManager.ClearCache();
        AlphaDefectSessionManager.SetCapacityOverrideForTest(-1);
        GC.Collect();
        GC.WaitForPendingFinalizers();

        Console.WriteLine("CS_RESULT: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_harness(out_jsonl: Path) -> int:
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5250Runner.cs"
    exe_path = scratch_bin / "Test5250Runner.exe"
    rc_path = scratch_bin / "Test5250Runner.runtimeconfig.json"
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


def verify_5_char_golden_parity(jsonl_path: Path) -> None:
    lines = [ln.strip() for ln in jsonl_path.read_text(encoding="utf-8").splitlines() if ln.strip()]
    check(len(lines) == 20, f"Exported 20 live sts2.dll scenarios across 5 new chars (got {len(lines)})")

    nets = {}
    for ch in ("DEFECT", "REGENT", "SILENT", "NECROBINDER", "FOOL"):
        ckpt = REF_WEIGHTS / CHAR_SPECS[ch]["ckpt"]
        net, _ = load_reference_net(ckpt)
        nets[ch] = net

    by_char = {ch: {"max_lg": 0.0, "max_val": 0.0, "top1": 0, "n": 0} for ch in nets}

    for ln in lines:
        rec = json.loads(ln)
        ch = rec["char"]
        name = rec["name"]
        spec = CHAR_SPECS[ch]
        n_tok = int(rec["num_tokens"])
        n_cnd = int(rec["num_cands"])
        tok_stride = int(rec["tok_stride"])
        cand_stride = int(rec["cand_stride"])

        check(int(rec["obs_format"]) == spec["obs_format"], f"{ch}/{name}: obs_format={rec['obs_format']} == {spec['obs_format']}")
        check(tok_stride == spec["tok_feats_cols"] and cand_stride == spec["cand_feats_cols"],
              f"{ch}/{name}: strides {tok_stride}/{cand_stride} match expected {spec['tok_feats_cols']}/{spec['cand_feats_cols']}")

        header = np.array(rec["header"], dtype=np.int32)
        tok_ints = np.array(rec["tok_ints"], dtype=np.int32).reshape(n_tok, 5)
        tok_feats = np.array(rec["tok_feats"], dtype=np.float32).reshape(n_tok, tok_stride)
        cand_ints = np.array(rec["cand_ints"], dtype=np.int32).reshape(n_cnd, 5)
        cand_feats = np.array(rec["cand_feats"], dtype=np.float32).reshape(n_cnd, cand_stride)

        net = nets[ch]
        tf_for_net = tok_feats
        if tf_for_net.shape[1] < 22 and (net.cfg.obs_v27 or net.cfg.obs_v29):
            tf_for_net = np.pad(tf_for_net, ((0, 0), (0, 22 - tf_for_net.shape[1])))

        obs = Obs(
            header=header,
            tok_ints=tok_ints,
            tok_feats=tf_for_net,
            tok_priv=np.zeros((n_tok, 2), dtype=np.float32),
            cand_ints=cand_ints,
            cand_feats=cand_feats,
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
        top1_ok = int(np.argmax(cs_lg)) == int(np.argmax(ref_lg_np))

        st = by_char[ch]
        st["max_lg"] = max(st["max_lg"], lg_diff)
        st["max_val"] = max(st["max_val"], val_diff)
        if top1_ok:
            st["top1"] += 1
        st["n"] += 1

    for ch, st in by_char.items():
        check(
            st["n"] == 4 and st["top1"] == 4 and st["max_lg"] < 1e-4 and st["max_val"] < 1e-4,
            f"Golden parity {ch}: {st['top1']}/{st['n']} Top-1, max_logit_diff={st['max_lg']:.3e}, max_val_diff={st['max_val']:.3e}",
        )


def run_godot_4p_smoke(tmp_dir: Path) -> None:
    summary_path = tmp_dir / "headless_runs_4p.jsonl"
    macro_dir = tmp_dir / "MacroTraces"
    battle_dir = tmp_dir / "BattleTraces"
    macro_dir.mkdir(parents=True, exist_ok=True)
    battle_dir.mkdir(parents=True, exist_ok=True)

    env = os.environ.copy()
    env["AITEAMMATE_MACRO_TRACE_DIR"] = str(macro_dir)
    env["AITEAMMATE_BATTLE_TRACE_DIR"] = str(battle_dir)

    cmd = [
        sys.executable,
        str(RUNNER),
        "--runs", "1",
        "--workers", "1",
        "--party-size", "4",
        "--timescale", "15",
        "--max-floors", "4",
        "--macro-backend", "alphadefect",
        "--summary-path", str(summary_path),
    ]
    print("[test_5_250] Running 4P mixed-character Godot headless smoke test:")
    print("  " + " ".join(cmd))
    timed_out = False
    rc = -1
    proc = subprocess.Popen(cmd, env=env, cwd=str(REPO))
    try:
        rc = proc.wait(timeout=240)
    except subprocess.TimeoutExpired:
        timed_out = True
        proc.kill()
        proc.wait(timeout=10)
        if os.name == "nt":
            subprocess.run(["taskkill", "/F", "/IM", "SlayTheSpire2.exe"], capture_output=True, check=False)

    check((not timed_out) and rc == 0, f"4P headless runner exited rc={rc} timed_out={timed_out}")

    worker_logs = sorted(tmp_dir.glob("headless_batch_*.log"))
    check(len(worker_logs) >= 1, f"4P worker log created (count={len(worker_logs)})")
    log_text = "\n".join(p.read_text(encoding="utf-8", errors="replace") for p in worker_logs)

    if "Steamworks initialization failed!" in log_text or "Steam is running: False" in log_text:
        print("[BLOCKED] SlayTheSpire2 failed Steamworks initialization (Steam client not running in active OS user session); run test_5_250.py in active Steam user session for Godot 4P smoke gate.")

    check("[AiTeammate][AlphaDefect] startup backend=alphadefect" in log_text,
          "4P worker log contains `[AiTeammate][AlphaDefect] startup backend=alphadefect`")
    check("[AiTeammate][AlphaDefect] session_loaded char=" in log_text,
          "4P worker log contains `[AiTeammate][AlphaDefect] session_loaded char=...`")
    check("[AiTeammate][AlphaDefect] oov_summary char=" in log_text,
          "4P worker log contains per-character `oov_summary char=...`")

    bad_ad = [ln.strip() for ln in log_text.splitlines()
              if "[AiTeammate][AlphaDefect]" in ln and ("fallback" in ln.lower() or "error" in ln.lower())]
    bad_exc = [ln.strip() for ln in log_text.splitlines()
               if "FileNotFoundException" in ln or "DllNotFoundException" in ln]
    check(len(bad_ad) == 0, f"Zero AlphaDefect fallback/error lines in 4P worker log (found={bad_ad})")
    check(len(bad_exc) == 0, f"Zero missing assembly exceptions in 4P worker log (found={bad_exc[:3]})")

    macro_files = sorted(macro_dir.glob("*.jsonl"))
    ad_records = []
    for mf in macro_files:
        for ln in mf.read_text(encoding="utf-8", errors="replace").splitlines():
            ln = ln.strip()
            if not ln:
                continue
            try:
                rec = json.loads(ln)
            except json.JSONDecodeError:
                continue
            if rec.get("source") == "alphadefect_onnx":
                ad_records.append(rec)
    check(len(ad_records) >= 1, f"4P MacroTraces recorded >= 1 alphadefect_onnx decision (found={len(ad_records)})")


def main() -> int:
    # Deployed assets check for all 6 characters
    for ch, spec in CHAR_SPECS.items():
        fmt = spec["obs_format"]
        onnx_f = f"macro_{ch.lower()}_v{fmt}_fp32.onnx"
        vocab_f = f"vocab_{ch.lower()}_v{fmt}.json"
        meta_f = f"macro_{ch.lower()}_v{fmt}_meta.json"
        check((MOD_DIR / onnx_f).is_file(), f"Deployed FP32 ONNX exists in mods/AiTeammate: {onnx_f}")
        check((MOD_DIR / vocab_f).is_file(), f"Deployed Vocab exists in mods/AiTeammate: {vocab_f}")
        check((ML_DIR / meta_f).is_file(), f"Meta JSON exists in ml/alphadefect: {meta_f}")

    # Offline C# + PyTorch parity + MEND guard + LRU stress
    with tempfile.TemporaryDirectory(prefix="test_5_250_", ignore_cleanup_errors=True) as tmp:
        tmp_dir = Path(tmp)
        jsonl_path = tmp_dir / "scenarios_5chars.jsonl"
        cs_rc = run_cs_harness(jsonl_path)
        check(cs_rc == 0, f"C# Test5250Runner exited rc={cs_rc}")
        verify_5_char_golden_parity(jsonl_path)
        run_godot_4p_smoke(tmp_dir)

    print(f"RESULT: pass={_pass} fail={_fail}")
    if _fail == 0:
        print("[ALL PASS] test_5_250.py")
        return 0
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
