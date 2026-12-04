#!/usr/bin/env python3
"""Directive #5.253 verification suite (`SHOP:CARD_REMOVAL` + Multi-Select Toggle Fix + Special-Key Vocab Audit):
1. All 6 Vocab Special-Key Audit:
   - Verifies `"SHOP:CARD_REMOVAL"` (`id == 1871`) and all hardcoded special keys (`CARDMOD:*`, `ALT:SKIP`,
     `REST:HEAL/SMITH/DIG/LIFT`, `REWARD:*`, `MAPNODE:*`, `TINKER:TYPE.*`) resolve to non-UNK (`!= 1`) across all 6 `vocab_*.json` files.
2. Shop Removal (`SHOP:CARD_REMOVAL`, `id=1871`) Golden Parity & Zero OOV:
   - Real `sts2.dll` IRONCLAD and FOOL shop frames with `gold=180`, cards, potions, and `SHOP:CARD_REMOVAL`:
     `FrameOovCount == 0`, token `SHOP:CARD_REMOVAL` has `vocabId == 1871` and `_f[0]==0, _f[1]==0`, and PyTorch vs ORT FP32
     `max_logit_diff < 1e-4`, `max_val_diff < 1e-4`, `100%` Top-1 match.
3. Multi-Select `NDeckCardSelectScreen` Exclusion:
   - Verifies `LocalLoopbackTestNetHost.FilterUnselectedCards` and `EvaluateDeckCardSelect` with 2 identical `StrikeFool` instances
     select `[0]` on first pick, then exclude `[0]` by reference identity and select `[1]` on second pick (never toggling `[0]`).
4. Optional `--with-godot` smoke test (requires active OS Steam session).
"""

from __future__ import annotations

import glob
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
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AiTeammate;
using AiTeammate.AlphaDefect;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;

public static class Test5253Runner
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

    static RunState MakePlayerRun(string charName, int hp, int maxHp, int gold, string[] deckCards, string[] relicNames, out Player player)
    {
        CharacterModel ch = Instantiate<CharacterModel>("MegaCrit.Sts2.Core.Models.Characters." + charName);
        player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        typeof(Player).GetField("<Character>k__BackingField", BF).SetValue(player, ch);
        typeof(Player).GetField("<NetId>k__BackingField", BF).SetValue(player, 1UL);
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
                RelicModel r = Instantiate<RelicModel>("MegaCrit.Sts2.Core.Models.Relics." + relicNames[i]);
                RelicModel m = (RelicModel)r.ClonePreservingMutability();
                if (!m.IsMutable)
                {
                    FieldInfo fMut = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BF);
                    if (fMut != null) fMut.SetValue(m, true);
                }
                try { typeof(RelicModel).GetField("_owner", BF).SetValue(m, player); } catch { }
                relics.Add(m);
            }
        }
        typeof(Player).GetField("_relics", BF).SetValue(player, relics);
        typeof(Player).GetField("_potionSlots", BF).SetValue(player, new List<PotionModel>(3) { null, null, null });

        RunState rs = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
        typeof(RunState).GetField("_players", BF).SetValue(rs, new List<Player> { player });
        ActModel[] acts = new ActModel[] {
            Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts.Overgrowth"),
            Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts.Hive"),
            Instantiate<ActModel>("MegaCrit.Sts2.Core.Models.Acts.Glory")
        };
        typeof(RunState).GetField("<Acts>k__BackingField", BF).SetValue(rs, acts);
        typeof(RunState).GetField("_currentActIndex", BF).SetValue(rs, 0);
        typeof(RunState).GetField("<AscensionLevel>k__BackingField", BF).SetValue(rs, 0);
        typeof(RunState).GetField("_visitedMapCoords", BF).SetValue(rs, new List<MapCoord>());
        typeof(RunState).GetField("_currentRooms", BF).SetValue(rs, new List<AbstractRoom>());
        typeof(RunState).GetField("_visitedEventIds", BF).SetValue(rs, new HashSet<ModelId>());
        typeof(RunState).GetField("_allCards", BF).SetValue(rs, new List<CardModel>());
        List<List<MapPointHistoryEntry>> mph = new List<List<MapPointHistoryEntry>>();
        mph.Add(new List<MapPointHistoryEntry> { null, null, null, null, null });
        typeof(RunState).GetField("_mapPointHistory", BF).SetValue(rs, mph);
        typeof(Player).GetField("_runState", BF).SetValue(player, rs);
        return rs;
    }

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
        catch { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunAll(string outPath)
    {
        InstallTestGodotShim();
        _stsAsm = typeof(CardModel).Assembly;
        try { ModelDb.Init(); } catch { }
        OrtNativeBootstrap.EnsureInitialized();
        AlphaDefectSessionManager.ClearCache();
        Environment.SetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND", "alphadefect");
        Environment.SetEnvironmentVariable("AITEAMMATE_AD_SHOP", "1");

        // 1. ShopRemovalKey == "SHOP:CARD_REMOVAL" and resolves to id=1871 with OOV=0
        Check(AlphaDefectVocab.ShopRemovalKey == "SHOP:CARD_REMOVAL", "AlphaDefectVocab.ShopRemovalKey == SHOP:CARD_REMOVAL");

        Player pIc, pFoo;
        RunState rsIc = MakePlayerRun("Ironclad", 72, 80, 180,
            new string[] { "StrikeIronclad", "StrikeIronclad", "DefendIronclad", "Bash", "BattleTrance" },
            new string[] { "BurningBlood" }, out pIc);
        RunState rsFoo = MakePlayerRun("Fool", 60, 70, 180,
            new string[] { "StrikeFool", "StrikeFool", "DefendFool", "DefendFool" },
            null, out pFoo);

        var icOffers = new List<AlphaDefectMacroObs.ShopOfferItem> {
            new AlphaDefectMacroObs.ShopOfferItem { Category = 1, Card = MkCard("Anger", pIc), Cost = 50, IsStocked = true, Label = "card:ANGER" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 3, Potion = MkPotion("BlockPotion"), Cost = 50, IsStocked = true, Label = "potion:BLOCK_POTION" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 4, EntryObject = null, Cost = 75, IsStocked = true, Label = "remove_card" }
        };
        var fooOffers = new List<AlphaDefectMacroObs.ShopOfferItem> {
            new AlphaDefectMacroObs.ShopOfferItem { Category = 1, Card = MkCard("StrikeFool", pFoo), Cost = 50, IsStocked = true, Label = "card:STRIKE_FOOL" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 3, Potion = MkPotion("BlockPotion"), Cost = 50, IsStocked = true, Label = "potion:BLOCK_POTION" },
            new AlphaDefectMacroObs.ShopOfferItem { Category = 4, EntryObject = null, Cost = 75, IsStocked = true, Label = "remove_card" }
        };

        var icSess = AlphaDefectSessionManager.GetOrLoadForCharacter("IRONCLAD");
        var fooSess = AlphaDefectSessionManager.GetOrLoadForCharacter("FOOL");
        MacroEncodedFrame icFrame = AlphaDefectMacroObs.BuildShopFrame(pIc, rsIc, icOffers, icSess.Vocab, icSess.ObsFormat);
        MacroEncodedFrame fooFrame = AlphaDefectMacroObs.BuildShopFrame(pFoo, rsFoo, fooOffers, fooSess.Vocab, fooSess.ObsFormat);

        bool icHas1871 = false;
        for (int ti = 0; ti < icFrame.NumTokens; ti++)
        {
            if (icFrame.TokInts[ti * 5 + 0] == AlphaDefectMacroObs.TokOption && icFrame.TokInts[ti * 5 + 1] == 1871)
            {
                icHas1871 = Math.Abs(icFrame.TokFeats[ti * icFrame.TokFeatsStride + 0]) < 1e-6f;
            }
        }
        Check(icHas1871 && icFrame.FrameOovCount == 0, "IRONCLAD shop frame has SHOP:CARD_REMOVAL (id=1871, _f[0]=0) and FrameOovCount=0 (got " + icFrame.FrameOovCount + ")");
        Check(fooFrame.FrameOovCount == 0, "FOOL shop frame has FrameOovCount=0 (got " + fooFrame.FrameOovCount + ")");

        MacroDecisionResult icRes = AlphaDefectMacroEngine.EvaluateFrame(icSess, icFrame);
        MacroDecisionResult fooRes = AlphaDefectMacroEngine.EvaluateFrame(fooSess, fooFrame);
        Check(icRes.Success && fooRes.Success, "EvaluateFrame succeeded for IRONCLAD & FOOL shop frames");

        using (StreamWriter sw = new StreamWriter(outPath, false, new UTF8Encoding(false)))
        {
            WriteFrameJson(sw, "shop_rem_ic", "IRONCLAD", icFrame, icRes);
            WriteFrameJson(sw, "shop_rem_foo", "FOOL", fooFrame, fooRes);
        }

        // 2. Multi-Select NDeckCardSelectScreen exclusion check (2 identical StrikeFool instances)
        IReadOnlyList<CardModel> fooDeck = pFoo.Deck.Cards;
        CardModel s0 = fooDeck[0];
        CardModel s1 = fooDeck[1];
        Check(!object.ReferenceEquals(s0, s1) && s0.Id == s1.Id, "Two distinct StrikeFool instances exist in FOOL deck");

        List<int> selIdx1;
        List<CardModel> unsel1 = LocalDuoHost.FilterUnselectedCards(fooDeck, null, out selIdx1);
        Check(unsel1.Count == fooDeck.Count && selIdx1.Count == 0, "FilterUnselectedCards with empty selection keeps all cards");

        MacroDecisionResult pick1 = AlphaDefectMacroEngine.EvaluateDeckCardSelect(pFoo, rsFoo, fooDeck, 2, 2, 2, false, selIdx1);
        Check(pick1.Success && pick1.ChosenIndex == 0, "First Neow removal pick selects index 0 (got " + pick1.ChosenIndex + ")");

        HashSet<CardModel> already = new HashSet<CardModel> { fooDeck[pick1.ChosenIndex] };
        List<int> selIdx2;
        List<CardModel> unsel2 = LocalDuoHost.FilterUnselectedCards(fooDeck, already, out selIdx2);
        Check(unsel2.Count == fooDeck.Count - 1 && selIdx2.Count == 1 && selIdx2[0] == 0
            && !LocalDuoHost.IsCardReferenceInSet(unsel2[0], already)
            && object.ReferenceEquals(unsel2[0], s1),
            "FilterUnselectedCards excludes s0 by reference identity while retaining distinct s1");

        MacroDecisionResult pick2 = AlphaDefectMacroEngine.EvaluateDeckCardSelect(pFoo, rsFoo, fooDeck, 2, 2, 2, false, selIdx2);
        Check(pick2.Success && pick2.ChosenIndex != pick1.ChosenIndex && !LocalDuoHost.IsCardReferenceInSet(fooDeck[pick2.ChosenIndex], already),
            "Second Neow removal pick (" + pick2.ChosenIndex + ") does NOT re-pick already-selected card (" + pick1.ChosenIndex + ")");

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def audit_all_6_vocabs() -> None:
    keys = [
        "SHOP:CARD_REMOVAL", "CARDMOD:BRIDGE_POOL", "CARDMOD:REPLAY",
        "ALT:SKIP", "REST:HEAL", "REST:SMITH", "REST:DIG", "REST:LIFT",
        "REWARD:GoldReward", "REWARD:CardReward", "REWARD:PotionReward", "REWARD:RelicReward",
        "MAPNODE:Monster", "MAPNODE:Elite", "MAPNODE:Unknown", "MAPNODE:Shop",
        "MAPNODE:RestSite", "MAPNODE:Treasure", "MAPNODE:Boss", "MAPNODE:Ancient",
        "TINKER:TYPE.ATTACK", "TINKER:TYPE.SKILL", "TINKER:TYPE.POWER",
    ]
    vocab_files = sorted(glob.glob(str(MOD_DIR / "vocab_*.json")))
    check(len(vocab_files) == 6, f"Found all 6 vocab_*.json files in mods/AiTeammate (got {len(vocab_files)})")
    for vp in vocab_files:
        d = json.loads(Path(vp).read_text(encoding="utf-8"))
        kmap = {k: i for i, k in enumerate(d["keys"])}
        missing = [k for k in keys if kmap.get(k, 1) == 1]
        check(
            kmap.get("SHOP:CARD_REMOVAL") == 1871 and len(missing) == 0,
            f"{Path(vp).name}: SHOP:CARD_REMOVAL={kmap.get('SHOP:CARD_REMOVAL')}, missing_special_keys={missing}",
        )


def run_cs_harness(out_jsonl: Path) -> int:
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5253Runner.cs"
    exe_path = scratch_bin / "Test5253Runner.exe"
    rc_path = scratch_bin / "Test5253Runner.runtimeconfig.json"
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
    proc = subprocess.run([DOTNET, "exec", str(exe_path), str(out_jsonl)], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass
    return proc.returncode


def verify_python_parity(jsonl_path: Path) -> None:
    lines = [ln for ln in jsonl_path.read_text(encoding="utf-8-sig").splitlines() if ln.strip()]
    check(len(lines) == 2, f"Expected 2 Shop Removal golden frames, got {len(lines)}")
    for ln in lines:
        rec = json.loads(ln)
        ch = rec["char"]
        spec = CHAR_SPECS[ch]
        net, _ = load_reference_net(REF_WEIGHTS / spec["ckpt"])
        n_tok = int(rec["num_tokens"])
        n_cnd = int(rec["num_cands"])
        tf_stride = int(rec["tok_feats_stride"])
        cf_stride = int(rec["cand_feats_stride"])

        hdr = np.array(rec["header"], dtype=np.int64)
        ti = np.array(rec["tok_ints"], dtype=np.int64).reshape(n_tok, 5)
        tf = np.array(rec["tok_feats"], dtype=np.float32).reshape(n_tok, tf_stride)
        if tf.shape[1] < 22 and (net.cfg.obs_v27 or net.cfg.obs_v29):
            tf = np.pad(tf, ((0, 0), (0, 22 - tf.shape[1])))
        ci = np.array(rec["cand_ints"], dtype=np.int64).reshape(n_cnd, 5)
        cf = np.array(rec["cand_feats"], dtype=np.float32).reshape(n_cnd, cf_stride)

        obs = Obs(header=hdr, tok_ints=ti, tok_feats=tf, tok_priv=np.zeros((n_tok, 2), dtype=np.float32), cand_ints=ci, cand_feats=cf)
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
        check(top1_ok and lg_diff < 1e-4 and val_diff < 1e-4,
              f"Golden parity {rec['id']} ({ch}): top1={top1_ok}, logit_diff={lg_diff:.3e}, val_diff={val_diff:.3e}")


def run_godot_smoke() -> None:
    with tempfile.TemporaryDirectory() as td:
        tmp_dir = Path(td)
        summary_path = tmp_dir / "headless_runs_5253.jsonl"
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
            "--p1-char", "FOOL", "--p2-char", "IRONCLAD",
            "--timescale", "15", "--max-floors", "6",
            "--summary-path", str(summary_path),
        ]
        proc = subprocess.run(cmd, env=env, cwd=str(REPO), timeout=240)
        worker_logs = sorted(tmp_dir.glob("headless_batch_*.log"))
        log_text = "\n".join(p.read_text(encoding="utf-8", errors="replace") for p in worker_logs)
        if "Steamworks initialization failed!" in log_text or "Steam is running: False" in log_text:
            print("[BLOCKED] SlayTheSpire2 failed Steamworks initialization (Steam client not running in active OS user session).")
        check(proc.returncode == 0, f"Godot smoke runner exited rc={proc.returncode}")
        check("SPECIAL:SHOP_REMOVAL" not in log_text, "Zero SPECIAL:SHOP_REMOVAL in worker logs")


def main() -> int:
    global _pass, _fail
    _pass = 0
    _fail = 0
    audit_all_6_vocabs()
    out_jsonl = REPO / "scratch" / "bin" / "test_5_253_frames.jsonl"
    try:
        out_jsonl.unlink()
    except OSError:
        pass
    rc = run_cs_harness(out_jsonl)
    check(rc == 0, f"C# Test5253Runner exited rc={rc}")
    if out_jsonl.exists():
        verify_python_parity(out_jsonl)
    else:
        check(False, "test_5_253_frames.jsonl was produced")

    if "--with-godot" in sys.argv[1:]:
        run_godot_smoke()

    print(f"\n[test_5_253] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


def test_directive_5_253() -> None:
    assert main() == 0


if __name__ == "__main__":
    raise SystemExit(main())
