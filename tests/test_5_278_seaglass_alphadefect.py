#!/usr/bin/env python3
"""Directive #5.278 verification suite (SeaGlass FromSimpleGridForRewards -> AlphaDefect macro card reward):
1. Static source-contract checks:
   - CardSelectFromSimpleGridForRewardsPatch wires AlphaDefectMacroEngine.EvaluateCardRewardOptions
     when IsActiveForPlayer(player) && list.Count <= 31, selects indices via
     SelectGridRewardIndicesFromAlphaDefectLogits, logs [AiTeammate][AlphaDefect] grid-rewards
     & MacroTraceRecorder, and smoothly falls back to SortCardsByDynamicValueDesc +
     SelectCardsForOptionalGrid (source=card_scores).
   - SelectGridRewardIndicesFromAlphaDefectLogits implements 0.35f progressive margin & optionalCap.
   - C# 5 safe; protected assets untouched; dual-side AiTeammate.dll SHA-256 identical.
2. Offline C# Runtime Unit Tests (Test5278Runner):
   - SeaGlass 0..15 with Skip logit (2.0) above all 15 cards -> returns 0 indices.
   - SeaGlass 0..15 with 2 core cross-class cards > Skip (3.8, 3.1 > 2.0, rest < 1.5) -> returns exact 2 in desc order.
   - SeaGlass 0..15 with 6 cards > Skip -> triggers optionalCap=3 & progressive margin, returns at most 3 cards.
   - Progressive margin boundary (`k * 0.35f`) stops bloat when 3rd card fails `skip + 0.70f`.
   - Fixed required select (`MinSelect=3, MaxSelect=3`) ignores Skip and returns exact Top-3.
   - Live `CardSelectFromSimpleGridForRewardsPatch.Prefix` fallback to `SelectCardsForOptionalGrid` when AlphaDefect has no loaded weights.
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
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using AiTeammate;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

internal static class Test5278Entry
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
        Type runner = typeof(Test5278Entry).Assembly.GetType("Test5278Runner");
        MethodInfo mi = runner.GetMethod("RunAll", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (int)mi.Invoke(null, null);
    }
}

internal static class Test5278Runner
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

    private static List<int> SelectLogits(float[] logits, int cardCount, int minSel, int maxSel, bool allowSkip, int optCap)
    {
        MethodInfo mi = typeof(FlowPatches).GetMethod("SelectGridRewardIndicesFromAlphaDefectLogits", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return (List<int>)mi.Invoke(null, new object[] { logits, cardCount, minSel, maxSel, allowSkip, optCap });
    }

    private static void EnableLocalDuoBotHost()
    {
        BindingFlags sf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        FieldInfo f = typeof(LocalDuoHost).GetField("_activeHost", sf);
        object host = FormatterServices.GetUninitializedObject(f.FieldType);
        PropertyInfo connProp = f.FieldType.GetProperty("IsConnected", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (connProp != null && connProp.CanWrite)
        {
            connProp.SetValue(host, true, null);
        }
        else
        {
            FieldInfo cf = f.FieldType.GetField("<IsConnected>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? f.FieldType.GetField("_isConnected", BindingFlags.Instance | BindingFlags.NonPublic);
            if (cf != null) cf.SetValue(host, true);
        }
        f.SetValue(null, host);
        Environment.SetEnvironmentVariable("AITEAMMATE_PARTY_SIZE", "2");
        LocalSquadManager5_209.ConfiguredSquadSize = 2;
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

    private static CardModel MakeDetachedCard(Assembly stsAsm, string typeName, string entryName)
    {
        Type t = null;
        Type[] all = stsAsm.GetTypes();
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i].Name == typeName) { t = all[i]; break; }
        }
        CardModel card = (CardModel)Activator.CreateInstance(t, true);
        FieldInfo mut = typeof(AbstractModel).GetField("<IsMutable>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (mut != null) mut.SetValue(card, true);
        FieldInfo idF = typeof(AbstractModel).GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        idF.SetValue(card, new ModelId("CARD", entryName));
        return card;
    }

    private static CardSelectorPrefs MakePrefs(int minSel, int maxSel)
    {
        object boxed = default(CardSelectorPrefs);
        BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        typeof(CardSelectorPrefs).GetField("<MinSelect>k__BackingField", bf).SetValue(boxed, minSel);
        typeof(CardSelectorPrefs).GetField("<MaxSelect>k__BackingField", bf).SetValue(boxed, maxSel);
        return (CardSelectorPrefs)boxed;
    }

    internal static int RunAll()
    {
        // Case 1: SeaGlass 0..15 with Skip logit = 2.0 above all 15 cards -> exact 0 indices
        float[] logitsAllSkip = new float[16];
        for (int i = 0; i < 15; i++) logitsAllSkip[i] = 0.5f + i * 0.08f; // max 1.62f < 2.0f
        logitsAllSkip[15] = 2.0f;
        List<int> res1 = SelectLogits(logitsAllSkip, 15, 0, 15, true, 3);
        Assert(res1 != null && res1.Count == 0,
            "SeaGlass 0..15 when Skip logit (2.0) > all 15 card logits returns exact 0 cards");

        // Case 2: SeaGlass 0..15 with 2 core cards > Skip (idx 11 = 3.8, idx 4 = 3.1 > 2.0, rest < 1.5) -> exact 2 in desc order [11, 4]
        float[] logitsTwoCore = new float[16];
        for (int i = 0; i < 15; i++) logitsTwoCore[i] = 0.4f + (i % 5) * 0.2f; // < 1.5
        logitsTwoCore[4] = 3.1f;
        logitsTwoCore[11] = 3.8f;
        logitsTwoCore[15] = 2.0f;
        List<int> res2 = SelectLogits(logitsTwoCore, 15, 0, 15, true, 3);
        Assert(res2 != null && res2.Count == 2 && res2[0] == 11 && res2[1] == 4,
            "SeaGlass 0..15 with 2 cards above Skip returns exact 2 indices [11, 4] in descending order");

        // Case 3: SeaGlass 0..15 with 6 cards > Skip -> triggers optionalCap=3 -> at most 3 cards
        float[] logitsSixHigh = new float[16];
        for (int i = 0; i < 15; i++) logitsSixHigh[i] = 0.5f;
        logitsSixHigh[1] = 3.0f;
        logitsSixHigh[3] = 3.3f;
        logitsSixHigh[5] = 3.6f;
        logitsSixHigh[7] = 3.9f;
        logitsSixHigh[9] = 4.2f;
        logitsSixHigh[13] = 4.5f;
        logitsSixHigh[15] = 2.0f;
        List<int> res3 = SelectLogits(logitsSixHigh, 15, 0, 15, true, 3);
        Assert(res3 != null && res3.Count == 3 && res3[0] == 13 && res3[1] == 9 && res3[2] == 7,
            "SeaGlass 0..15 with 6 cards above Skip enforces optionalCap=3 -> returns top 3 [13, 9, 7]");

        // Case 4: Progressive margin k * 0.35f stops bloat (skip=2.0 -> 1st > 2.0, 2nd > 2.35, 3rd needs > 2.70 so 2.50 is rejected)
        float[] logitsMargin = new float[16];
        for (int i = 0; i < 15; i++) logitsMargin[i] = -1.0f;
        logitsMargin[0] = 3.20f;
        logitsMargin[1] = 2.60f;
        logitsMargin[2] = 2.50f;
        logitsMargin[15] = 2.00f;
        List<int> res4 = SelectLogits(logitsMargin, 15, 0, 15, true, 3);
        Assert(res4 != null && res4.Count == 2 && res4[0] == 0 && res4[1] == 1,
            "Progressive anti-bloat margin k*0.35f accepts [0,1] and rejects 3rd card (2.50 <= 2.0 + 0.70)");

        // Case 5: Fixed required pick MinSelect=3, MaxSelect=3 ignores high Skip logit (99.0) and returns exact Top-3
        float[] logitsReq = new float[6] { 1.0f, 4.2f, 2.5f, 3.8f, 0.2f, 99.0f };
        List<int> res5 = SelectLogits(logitsReq, 5, 3, 3, false, 3);
        Assert(res5 != null && res5.Count == 3 && res5[0] == 1 && res5[1] == 3 && res5[2] == 2,
            "Fixed required MinSelect=3, MaxSelect=3 ignores Skip and returns exact Top-3 [1, 3, 2]");

        // Case 6: CardSelectFromSimpleGridForRewardsPatch.Prefix smoothly falls back to card_scores when AlphaDefect is inactive/unloaded
        EnableLocalDuoBotHost();
        Player bot = MakeAiBotPlayer(2UL);
        Assembly stsAsm = typeof(CardModel).Assembly;
        FlowCoordinator.CardScores["CARD.SG_LOW"] = 30.0;
        FlowCoordinator.CardScores["CARD.SG_HIGH"] = 99.0;
        List<CardCreationResult> sgPool = new List<CardCreationResult>();
        for (int i = 0; i < 14; i++)
        {
            sgPool.Add(new CardCreationResult(MakeDetachedCard(stsAsm, "StrikeSilent", "SG_LOW")));
        }
        sgPool.Add(new CardCreationResult(MakeDetachedCard(stsAsm, "Footwork", "SG_HIGH")));
        CardSelectorPrefs seaGlassPrefs = MakePrefs(0, 15);
        Task<IEnumerable<CardModel>> task = null;
        bool orig = FlowPatches.CardSelectFromSimpleGridForRewardsPatch.Prefix(null, sgPool, bot, seaGlassPrefs, ref task);
        List<CardModel> fbSelected = new List<CardModel>(task.Result);
        Assert(!orig && fbSelected.Count == 1 && fbSelected[0].Id.Entry == "SG_HIGH",
            "SeaGlass 0..15 falls back cleanly to card_scores SelectCardsForOptionalGrid picking SG_HIGH only");

        Console.WriteLine(string.Format("C# Summary: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    frp_cs = (REPO / "src" / "FlowAndRoomPatches.cs").read_text(encoding="utf-8")
    grid_rewards_slice = slice_between(frp_cs, "public static class CardSelectFromSimpleGridForRewardsPatch", "public static class CardSelectFromChooseABundleScreenPatch")
    helper_slice = slice_between(frp_cs, "internal static List<int> SelectGridRewardIndicesFromAlphaDefectLogits(", "internal static List<CardModel> SelectCardsForOptionalGrid(")

    check("SelectGridRewardIndicesFromAlphaDefectLogits(" in grid_rewards_slice
          and "AlphaDefectMacroEngine.EvaluateCardRewardOptions(" in grid_rewards_slice
          and "AlphaDefectMacroEngine.IsActiveForPlayer(player)" in grid_rewards_slice
          and "list.Count <= 31" in grid_rewards_slice,
          "CardSelectFromSimpleGridForRewardsPatch integrates AlphaDefectMacroEngine.EvaluateCardRewardOptions")
    check("SelectCardsForOptionalGrid(sorted, player, minSelect, maxSelect, 3)" in grid_rewards_slice
          and "SortCardsByDynamicValueDesc(" in grid_rewards_slice
          and 'decisionSource = "alphadefect_onnx"' in grid_rewards_slice
          and 'decisionSource = "card_scores"' in grid_rewards_slice,
          "CardSelectFromSimpleGridForRewardsPatch preserves card_scores SelectCardsForOptionalGrid fallback")
    check("0.35f" in helper_slice and "optionalCap" in helper_slice and "clampedMin >= clampedMax" in helper_slice,
          "SelectGridRewardIndicesFromAlphaDefectLogits implements 0.35f progressive margin & optionalCap")

    combined = "\n".join([helper_slice, grid_rewards_slice])
    stripped = strip_comments_and_strings(combined)
    for tok in ("?.", "?[", "nameof(", "out var ", "out _", "??="):
        check(tok not in stripped, f"Modified slices C# 5 safe (no '{tok}')")
    check('$\"' not in combined, "Modified slices C# 5 safe (no '$\"')")

    check(REPO_DLL.exists() and GAME_DLL.exists() and sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
          f"Dual-side AiTeammate.dll SHA256 identical ({GAME_DLL})")
    git_out = subprocess.run(["git", "-C", str(REPO), "status", "--porcelain"], capture_output=True, text=True, check=True).stdout
    for protected in ("card_scores.json", "SpireStrategist.dll", "CombatSolver.dll", "STS2-RitsuLib.dll", ".onnx"):
        check(protected not in git_out, f"Protected asset '{protected}' untouched in git status")

    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5278Runner.cs"
    exe_path = scratch_bin / "Test5278Runner.exe"
    rc_path = scratch_bin / "Test5278Runner.runtimeconfig.json"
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
    check(proc.returncode == 0, f"C# Test5278Runner exited rc={proc.returncode}")

    print(f"\n[test_5_278_seaglass_alphadefect] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
