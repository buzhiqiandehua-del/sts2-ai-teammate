#!/usr/bin/env python3
"""Directive #5.244 verification suite:
1. Two-step neural delegation (Relics + Cards):
   - DeckDeepSetsEvaluator5_195.ScoreRelicIdMarginalResidual / ScoreRelicMarginalResidual
     produce finite non-zero residuals when weights are loaded and react to deck/relic composition.
   - Neural vs Legacy mode (AITEAMMATE_DRAFT_MODE):
     - In neural (default): ScoreMarginalResidual runs BOTH DeepSets + CrossAttn (no CrossAttn early-return),
       uses DeepSets alpha=42 cap=35 and CrossAttn alpha=24 cap=20, compresses card pre-neural scores
       (> -40) by 0.62, lifts [-25, 0) pre-neural card scores when combined neural delta is positive,
       compresses relic static spread around 40, and blocks fatal anti-synergy/Curse vetoes from flipping.
     - In legacy: preserves CrossAttn-first early-return, 18.0 cap, and < 0.0 soft lock.
2. Attribution logging & Seed determinism:
   - MacroTraceRecorder.BuildAttributionFieldsJson emits static_score, nn_score, ds_delta, ca_delta, deck_size.
   - HeadlessClimbRuntime.ResolveSeedForRun reads AITEAMMATE_SEED_BASE and offsets by CompletedRuns.
3. Upgraded macro_health_check.py:
   - Parses SlayTheSpire2.pck localization/zhs/cards.json & relics.json for 官方中文名 (ID).
   - Populates AvgPickFloor, AvgDeckSize, Static/NN in (a)/(a2), populates (b) campfire upgrades,
     fixes shop removal denominator (per run, no duplicate counting), and supports --inspect-items.
4. headless_climb_runner.py:
   - Supports --seed-base & --draft-mode and forwards AITEAMMATE_SEED_BASE / AITEAMMATE_DRAFT_MODE.
"""

import json
import os
import shutil
import struct
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
SCRIPTS_DIR = os.path.join(REPO, "scripts")
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
PCK_PATH = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\SlayTheSpire2.pck"

if SCRIPTS_DIR not in sys.path:
    sys.path.insert(0, SCRIPTS_DIR)

import headless_climb_runner as hcr
import macro_health_check as mhc


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def _build_synthetic_pck_v3(path, entries):
    blobs = []
    offset = 0
    meta = []
    for rel_path, content_bytes in entries.items():
        blobs.append(content_bytes)
        meta.append((rel_path, offset, len(content_bytes)))
        offset += len(content_bytes)

    dir_buf = bytearray()
    dir_buf += struct.pack("<I", len(meta))
    for rel_path, ofs, sz in meta:
        pbytes = rel_path.encode("utf-8") + b"\x00"
        dir_buf += struct.pack("<i", len(pbytes))
        dir_buf += pbytes
        dir_buf += struct.pack("<QQ", ofs, sz)
        dir_buf += b"\x00" * 16
        dir_buf += struct.pack("<I", 0)

    header_len = 4 + 4 * 5 + 8 * 2
    file_base = header_len
    data_blob = b"".join(blobs)
    dir_base = file_base + len(data_blob)
    header = struct.pack("<4sIIIIIQQ", b"GDPC", 3, 4, 5, 1, 2, file_base, dir_base)
    with open(path, "wb") as fh:
        fh.write(header)
        fh.write(data_blob)
        fh.write(dir_buf)


def test_python_tools():
    tmp = tempfile.mkdtemp(prefix="test_5_244_py_")
    try:
        # 1. Localization check (live PCK if present, plus synthetic PCK v3 test)
        syn_pck = os.path.join(tmp, "synthetic.pck")
        _build_synthetic_pck_v3(syn_pck, {
            "localization/zhs/cards.json": json.dumps({"SUBROUTINE.title": "子程序", "SHRUG_IT_OFF.title": "耸肩无视"}).encode("utf-8"),
            "localization/zhs/relics.json": json.dumps({"SCROLL_BOXES.title": "卷轴盒", "CONCOCT.title": "调配"}).encode("utf-8"),
        })
        sc, sr = mhc.load_zhs_localization(syn_pck)
        assert_true(sc.get("SUBROUTINE") == "子程序", f"synthetic PCK card zh mismatch: {sc}")
        assert_true(sr.get("SCROLL_BOXES") == "卷轴盒", f"synthetic PCK relic zh mismatch: {sr}")
        if os.path.isfile(PCK_PATH):
            lc, lr = mhc.load_zhs_localization(PCK_PATH)
            assert_true(len(lc) > 100 and len(lr) > 50, f"live PCK zhs extraction too small: {len(lc)}, {len(lr)}")

        # 2. Macro health check upgraded columns, campfire upgrades, shop-removal denom, --inspect-items
        logs = os.path.join(tmp, "logs")
        macro_dir = os.path.join(logs, "MacroTraces")
        snap_dir = os.path.join(logs, "Act2Snapshots", "snap-1")
        os.makedirs(macro_dir, exist_ok=True)
        os.makedirs(snap_dir, exist_ok=True)
        for ridx in range(6):
            lines = [
                {
                    "floor": 4, "act": 0, "player": "P1", "p1_char": "IRONCLAD", "p2_char": "DEFECT",
                    "decision_kind": "card_reward", "chosen": "CARD.SUBROUTINE",
                    "static_score": 44.0, "nn_score": 18.5, "ds_delta": 12.0, "ca_delta": 6.5, "deck_size": 14,
                    "self_deck": ["STRIKE_IRONCLAD+0", "SUBROUTINE+0", "BATTLE_TRANCE+0"],
                    "self_relics": ["BURNING_BLOOD"],
                },
                {"floor": 7, "act": 0, "player": "P1", "decision_kind": "rest_site", "chosen": "SMITH"},
                {"floor": 7, "act": 0, "player": "P1", "decision_kind": "rest_upgrade", "chosen": "CARD.BATTLE_TRANCE"},
                {"floor": 7, "act": 0, "player": "P2", "decision_kind": "rest_upgrade", "chosen": "DEFRAGMENT"},
                {
                    "floor": 9, "act": 0, "player": "P2", "p1_char": "IRONCLAD", "p2_char": "DEFECT",
                    "decision_kind": "relic_choice", "chosen": "RELIC.SCROLL_BOXES",
                    "static_score": 48.0, "nn_score": -11.0, "ds_delta": -7.0, "ca_delta": -4.0, "deck_size": 16,
                },
                # Both shop_purchase(remove_card) and card_removal at same player+floor should count once
                {"floor": 11, "act": 0, "player": "P1", "decision_kind": "shop_purchase", "chosen": "remove_card"},
                {"floor": 11, "act": 0, "player": "P1", "decision_kind": "card_removal", "chosen": "STRIKE_IRONCLAD"},
                {"floor": 14, "act": 0, "player": "P1", "decision_kind": "run_end", "chosen": "lose"},
            ]
            with open(os.path.join(macro_dir, f"macro-20261130-00{ridx}.jsonl"), "w", encoding="utf-8") as fh:
                for row in lines:
                    fh.write(json.dumps(row) + "\n")

        with open(os.path.join(snap_dir, "current_run_mp.save"), "w", encoding="utf-8") as fh:
            json.dump({
                "current_act_index": 1,
                "players": [
                    {"net_id": 1, "deck": [{"id": "CARD.STRIKE_IRONCLAD"}, {"id": "CARD.SUBROUTINE"}]},
                    {"net_id": 2, "deck": [{"id": "CARD.DEFEND_DEFECT"}, {"id": "CARD.DEFRAGMENT"}]},
                ],
            }, fh)

        out_md = os.path.join(logs, "latest_macro_health.md")
        rc = mhc.main([
            "--last", "50",
            "--logs-dir", logs,
            "--pck-path", syn_pck,
            "--inspect-items", "SCROLL_BOXES,SUBROUTINE",
            "--output", out_md,
        ])
        assert_true(rc == 0 and os.path.isfile(out_md), "macro_health_check failed")
        with open(out_md, "r", encoding="utf-8") as fh:
            txt = fh.read()
        for expected in (
            "AvgPickFloor", "AvgDeckSize", "Static/NN",
            "子程序 (SUBROUTINE)", "卷轴盒 (SCROLL_BOXES)",
            "BATTLE_TRANCE", "DEFRAGMENT",
            "## (d) Item Attribution Drilldown",
            "Avg Shop Removals / Run  : 1.00",
        ):
            assert_true(expected in txt, f"missing expected output token '{expected}' in:\n{txt}")

        # 3. headless_climb_runner --seed-base and --draft-mode parsing & env export
        args_leg = hcr.parse_args(["--runs", "4", "--seed-base", "1000", "--draft-mode", "legacy"])
        env_leg = hcr.build_env(args_leg, 4, os.path.join(tmp, "sum.jsonl"))
        assert_true(env_leg.get("AITEAMMATE_SEED_BASE") == "1000", "AITEAMMATE_SEED_BASE not set")
        assert_true(env_leg.get("AITEAMMATE_DRAFT_MODE") == "legacy", "AITEAMMATE_DRAFT_MODE=legacy not set")

        args_neu = hcr.parse_args(["--runs", "4"])
        env_neu = hcr.build_env(args_neu, 4, os.path.join(tmp, "sum2.jsonl"))
        assert_true(env_neu.get("AITEAMMATE_DRAFT_MODE") == "neural", "default AITEAMMATE_DRAFT_MODE should be neural")
        assert_true("AITEAMMATE_SEED_BASE" not in env_neu, "AITEAMMATE_SEED_BASE should be absent by default")
        print("[PASS] macro_health_check.py PCK/columns/inspect-items + headless_climb_runner flags")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


CS_TEST = r"""
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

public class Test5244Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static Player MakeDetachedPlayer(CharacterModel ch, CardModel[] cards, RelicModel[] relics)
    {
        Player pl = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        if (ch != null)
        {
            FieldInfo fChar = typeof(Player).GetField("<Character>k__BackingField", bf);
            if (fChar != null) fChar.SetValue(pl, ch);
        }
        CardPile pile = new CardPile(PileType.Deck);
        FieldInfo fCards = typeof(CardPile).GetField("_cards", bf);
        var clist = fCards != null ? (fCards.GetValue(pile) as List<CardModel>) : null;
        if (clist != null && cards != null)
        {
            for (int i = 0; i < cards.Length; i++) if (cards[i] != null) clist.Add(cards[i]);
        }
        FieldInfo fDeck = typeof(Player).GetField("<Deck>k__BackingField", bf);
        if (fDeck != null) fDeck.SetValue(pl, pile);

        FieldInfo fRel = typeof(Player).GetField("_relics", bf);
        if (fRel != null)
        {
            var rlist = new List<RelicModel>();
            if (relics != null)
            {
                for (int i = 0; i < relics.Length; i++) if (relics[i] != null) rlist.Add(relics[i]);
            }
            fRel.SetValue(pl, rlist);
        }
        return pl;
    }

    private static string BuildSyntheticDeepSetsJson(double alpha, float wRho3Val, float wCardBias, float wRelicVal)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{");
        sb.Append("\"deepsets_version\":2,");
        sb.AppendFormat(CultureInfo.InvariantCulture, "\"alpha\":{0:F2},\"scale\":1.0,", alpha);

        // w_card[24*18], b_card[24]
        AppendFilled(sb, "w_card", 24 * 18, wCardBias, true); sb.Append(",");
        AppendFilled(sb, "b_card", 24, 0.25f, false); sb.Append(",");
        // w_relic[16*12], b_relic[16]
        AppendFilled(sb, "w_relic", 16 * 12, wRelicVal, true); sb.Append(",");
        AppendFilled(sb, "b_relic", 16, 0.25f, false); sb.Append(",");
        // w_rho1[64*139], b_rho1[64] -> keep Clamp01 strictly in (0,1)
        AppendFilled(sb, "w_rho1", 64 * 139, 0.018f, true); sb.Append(",");
        AppendFilled(sb, "b_rho1", 64, 0.05f, false); sb.Append(",");
        // w_rho2[32*64], b_rho2[32] -> keep Clamp01 strictly in (0,1)
        AppendFilled(sb, "w_rho2", 32 * 64, 0.015f, true); sb.Append(",");
        AppendFilled(sb, "b_rho2", 32, 0.02f, false); sb.Append(",");
        // w_rho3[32], b_rho3[1] -> keep tanh linear (sum ~ 0.1..0.8, avoid tanh saturation)
        AppendFilled(sb, "w_rho3", 32, wRho3Val, false); sb.Append(",");
        AppendFilled(sb, "b_rho3", 1, -0.35f, false);
        sb.Append("}");
        return sb.ToString();
    }

    private static string BuildSyntheticCrossAttnJson(double alpha, float outWeight)
    {
        // AttnDim=24, TokenDim=22, RhoInDim=24*3+11=83, RhoH1=64, RhoH2=32
        StringBuilder sb = new StringBuilder();
        sb.Append("{");
        sb.Append("\"cross_attn_version\":2,");
        sb.AppendFormat(CultureInfo.InvariantCulture, "\"alpha\":{0:F2},\"scale\":1.0,", alpha);
        AppendFilled(sb, "w_q", 24 * 22, 0.08f, true); sb.Append(",");
        AppendFilled(sb, "b_q", 24, 0.1f, false); sb.Append(",");
        AppendFilled(sb, "w_k", 24 * 22, 0.08f, true); sb.Append(",");
        AppendFilled(sb, "b_k", 24, 0.1f, false); sb.Append(",");
        AppendFilled(sb, "w_v", 24 * 22, 0.08f, true); sb.Append(",");
        AppendFilled(sb, "b_v", 24, 0.1f, false); sb.Append(",");
        AppendFilled(sb, "w_rho1", 64 * 83, 0.025f, true); sb.Append(",");
        AppendFilled(sb, "b_rho1", 64, 0.20f, false); sb.Append(",");
        AppendFilled(sb, "w_rho2", 32 * 64, 0.025f, true); sb.Append(",");
        AppendFilled(sb, "b_rho2", 32, 0.20f, false); sb.Append(",");
        AppendFilled(sb, "w_rho3", 32, outWeight, false); sb.Append(",");
        AppendFilled(sb, "b_rho3", 1, 0.0f, false);
        sb.Append("}");
        return sb.ToString();
    }

    private static void AppendFilled(StringBuilder sb, string name, int len, float v, bool vary)
    {
        sb.Append("\"").Append(name).Append("\":[");
        for (int i = 0; i < len; i++)
        {
            if (i > 0) sb.Append(",");
            float val = vary ? (v * (1.0f + ((i % 7) - 3) * 0.15f)) : v;
            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:F4}", val);
        }
        sb.Append("]");
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string dllName = new AssemblyName(e.Name).Name + ".dll";
            string p1 = Path.Combine(stsDir, dllName);
            if (File.Exists(p1)) return Assembly.LoadFrom(p1);
            string p2 = Path.Combine(modDir, dllName);
            if (File.Exists(p2)) return Assembly.LoadFrom(p2);
            return null;
        };
        return RunTests();
    }

    private static int RunTests()
    {
        Assembly stsAsm = typeof(CardModel).Assembly;
        CharacterModel chIc = (CharacterModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Characters.Ironclad"), true);
        CharacterModel chSi = (CharacterModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Characters.Silent"), true);

        CardModel cShrug = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.ShrugItOff"), true);
        CardModel cPommel = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.PommelStrike"), true);
        CardModel cStrike = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad"), true);
        CardModel cDefend = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.DefendIronclad"), true);
        CardModel cDarkEmbrace = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.DarkEmbrace"), true);
        CardModel cCurse = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.AscendersBane"), true);
        CardModel cFeelNoPain = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.FeelNoPain"), true);
        CardModel cGrandFinale = (CardModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Cards.GrandFinale"), true);

        RelicModel rAkabeko = (RelicModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Relics.Akabeko"), true);
        RelicModel rAnchor = (RelicModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Relics.Anchor"), true);
        RelicModel rChemX = (RelicModel)Activator.CreateInstance(stsAsm.GetType("MegaCrit.Sts2.Core.Models.Relics.ChemicalX"), true);

        Player emptyDeckPlayer = MakeDetachedPlayer(chIc, new CardModel[] { cStrike, cDefend }, new RelicModel[] { });
        Player richDeckPlayer = MakeDetachedPlayer(chIc, new CardModel[] { cStrike, cDefend, cShrug, cShrug, cPommel, cPommel, cShrug, cPommel }, new RelicModel[] { rAkabeko });

        // 1. Live weight files: relic marginal residual non-zero and composition-sensitive
        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", null);
        bool dsLoadedReal = DeckDeepSetsEvaluator5_195.LoadFromPath(@"F:\dev\AiTeammate\mod\deepsets_draft_weights.json", true);
        bool caLoadedReal = CrossAttnDraftEvaluator5_208.Reload(@"F:\dev\AiTeammate\mod\cross_attn_draft_weights.json");
        Check(dsLoadedReal && caLoadedReal, "Real DeepSets & CrossAttn weight files loaded");

        double dRelEmpty = DeckDeepSetsEvaluator5_195.ScoreRelicIdMarginalResidual("ANCHOR", emptyDeckPlayer, null);
        double dRelRich = DeckDeepSetsEvaluator5_195.ScoreRelicIdMarginalResidual("ANCHOR", richDeckPlayer, null);
        Check(!double.IsNaN(dRelEmpty) && !double.IsInfinity(dRelEmpty) && Math.Abs(dRelEmpty) > 1e-6,
            string.Format(CultureInfo.InvariantCulture, "ScoreRelicIdMarginalResidual finite non-zero ({0:F3})", dRelEmpty));
        Check(Math.Abs(dRelEmpty - dRelRich) > 1e-4,
            string.Format(CultureInfo.InvariantCulture, "ScoreRelicIdMarginalResidual reacts to deck/relic composition (empty={0:F3}, rich={1:F3})", dRelEmpty, dRelRich));

        // 2. Neural vs Legacy bypass check on ScoreMarginalResidual
        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "neural");
        double totalNeural = DeckDeepSetsEvaluator5_195.ScoreMarginalResidual(cShrug, emptyDeckPlayer, null);
        double dsPart = DeckDeepSetsEvaluator5_195.LastDsDelta;
        double caPart = CrossAttnDraftEvaluator5_208.LastCaDelta;
        Check(Math.Abs(dsPart) > 1e-6 && Math.Abs(caPart) > 1e-6 && Math.Abs(totalNeural - (dsPart + caPart)) < 1e-6,
            string.Format(CultureInfo.InvariantCulture, "Neural mode sums BOTH DeepSets ({0:F2}) + CrossAttn ({1:F2}) = {2:F2}", dsPart, caPart, totalNeural));

        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "legacy");
        double totalLegacy = DeckDeepSetsEvaluator5_195.ScoreMarginalResidual(cShrug, emptyDeckPlayer, null);
        Check(Math.Abs(DeckDeepSetsEvaluator5_195.LastDsDelta) < 1e-9 && Math.Abs(totalLegacy - CrossAttnDraftEvaluator5_208.LastCaDelta) < 1e-6,
            string.Format(CultureInfo.InvariantCulture, "Legacy mode preserves CrossAttn-only residual ({0:F2}, dsDelta={1:F2})", totalLegacy, DeckDeepSetsEvaluator5_195.LastDsDelta));

        // 3. Authority caps & Relic anti-synergy veto protection with synthetic positive weights
        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "neural");
        Check(DeckDeepSetsEvaluator5_195.LoadFromJsonStringForTest(BuildSyntheticDeepSetsJson(42.0, 0.06f, 0.04f, 0.08f)), "Loaded synthetic positive DeepSets");
        Check(CrossAttnDraftEvaluator5_208.LoadFromJsonStringForTest(BuildSyntheticCrossAttnJson(24.0, 0.06f)), "Loaded synthetic positive CrossAttn");

        double synRel = DeckDeepSetsEvaluator5_195.ScoreRelicIdMarginalResidual("ANCHOR", emptyDeckPlayer, null);
        double synCard = DeckDeepSetsEvaluator5_195.ScoreMarginalResidual(cShrug, emptyDeckPlayer, null);
        double dsCapCheck = DeckDeepSetsEvaluator5_195.LastDsDelta;
        double caCapCheck = CrossAttnDraftEvaluator5_208.LastCaDelta;
        Check(synRel > 1.0 && synRel <= DeckDeepSetsEvaluator5_195.RelicResidualCap + 1e-6,
            string.Format(CultureInfo.InvariantCulture, "Relic DS residual positive and within [-35,+35] cap ({0:F2})", synRel));
        Check(Math.Abs(dsCapCheck) > 1e-4 && Math.Abs(dsCapCheck) <= 35.0 + 1e-6
            && Math.Abs(caCapCheck) > 1e-4 && Math.Abs(caCapCheck) <= 20.0 + 1e-6
            && Math.Abs(synCard - (dsCapCheck + caCapCheck)) < 1e-6,
            string.Format(CultureInfo.InvariantCulture, "Card neural caps respected and both models active (ds={0:F2} in [-35,35], ca={1:F2} in [-20,20])", dsCapCheck, caCapCheck));

        // Relic fatal anti-synergy / harmful duplicate protection:
        Player chemPlayer = MakeDetachedPlayer(chIc, new CardModel[] { cStrike, cDefend, cPommel }, new RelicModel[] { rAnchor });
        double scAnchor = RelicSemanticRegistry.ScoreRelicForDraft(rAnchor, chemPlayer, null, "treasure"); // duplicate owned -> -100!
        double scChemX = RelicSemanticRegistry.ScoreRelicForDraft(rChemX, chemPlayer, null, "treasure");   // 0 X-cards -> IsHarmfulForActor == true
        double staticChemX = RelicSemanticRegistry.EvaluateMacroValue(rChemX, chemPlayer, null) + 2.0;    // treasure +2
        Check(scAnchor <= -30.0,
            string.Format(CultureInfo.InvariantCulture, "Duplicate owned relic stays <= -30 despite strong positive weights (score={0:F2})", scAnchor));
        Check(scChemX <= staticChemX + 1e-6 && Math.Abs(RelicSemanticRegistry.LastStaticRelicScore - staticChemX) < 1e-4,
            string.Format(CultureInfo.InvariantCulture, "Harmful anti-synergy CHEMICAL_X cannot be lifted by positive neural weights (final={0:F2} <= static={1:F2})", scChemX, staticChemX));

        // Healthy relic static compression check with zero-output neural weights
        RelicModel rAkabekoCopy = rAkabeko;
        DeckDeepSetsEvaluator5_195.LoadFromJsonStringForTest(BuildSyntheticDeepSetsJson(42.0, 0.0f, 0.025f, 0.04f));
        CrossAttnDraftEvaluator5_208.LoadFromJsonStringForTest(BuildSyntheticCrossAttnJson(24.0, 0.0f));
        double scAkaZeroNn = RelicSemanticRegistry.ScoreRelicForDraft(rAkabekoCopy, chemPlayer, null, "treasure");
        double rawAka = RelicSemanticRegistry.EvaluateMacroValue(rAkabekoCopy, chemPlayer, null) + 2.0; // treasure +2
        double expectedCompressed = 40.0 + (rawAka - 40.0) * 0.55;
        double expectedEma = LearnedValueStore.GetRelicBonus("AKABEKO") * 1.5;
        Check(Math.Abs(RelicSemanticRegistry.LastStaticRelicScore - expectedCompressed) < 1e-4
            && Math.Abs(scAkaZeroNn - (expectedCompressed + expectedEma)) < 1e-4,
            string.Format(CultureInfo.InvariantCulture, "Relic static spread compressed around 40 in neural mode (static={0:F2}=={1:F2}, final={2:F2})", RelicSemanticRegistry.LastStaticRelicScore, expectedCompressed, scAkaZeroNn));

        // 4. Card soft lock release [-25, 0) & fatal veto protection (<= -40)
        // Use 30-card bloated Silent deck with an existing GrandFinale duplicate so preNeural is in [-25, 0)
        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "legacy");
        DeckDeepSetsEvaluator5_195.LoadFromJsonStringForTest(BuildSyntheticDeepSetsJson(42.0, 0.0f, 0.025f, 0.04f));
        CrossAttnDraftEvaluator5_208.LoadFromJsonStringForTest(BuildSyntheticCrossAttnJson(24.0, 0.0f));
        var bloatedList = new List<CardModel>();
        for (int i = 0; i < 40; i++) bloatedList.Add(cStrike);
        Player bloatedSilent = MakeDetachedPlayer(chSi, bloatedList.ToArray(), new RelicModel[] { });
        double preFnp = DeckSynergyEvaluator.ScoreCardDraft(cFeelNoPain, bloatedSilent, null);
        double preGf = DeckSynergyEvaluator.ScoreCardDraft(cGrandFinale, bloatedSilent, null);
        CardModel softCand = (preGf >= -25.0 && preGf < 0.0) ? cGrandFinale : cFeelNoPain;
        double preSoft = (preGf >= -25.0 && preGf < 0.0) ? preGf : preFnp;
        double preCurse = DeckSynergyEvaluator.ScoreCardDraft(cCurse, bloatedSilent, null);
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "INFO preFnp={0:F2}, preGf={1:F2}, preCurse={2:F2}", preFnp, preGf, preCurse));

        // Load strong positive weights yielding large positive marginal delta
        Check(DeckDeepSetsEvaluator5_195.LoadFromJsonStringForTest(BuildSyntheticDeepSetsJson(42.0, 0.08f, 0.04f, 0.08f)), "Loaded strong positive DS for soft-lock test");
        Check(CrossAttnDraftEvaluator5_208.LoadFromJsonStringForTest(BuildSyntheticCrossAttnJson(24.0, 0.08f)), "Loaded strong positive CA for soft-lock test");

        if (preSoft >= -25.0 && preSoft < 0.0)
        {
            double legSoft = DeckSynergyEvaluator.ScoreCardDraft(softCand, bloatedSilent, null);
            Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "neural");
            double neuSoft = DeckSynergyEvaluator.ScoreCardDraft(softCand, bloatedSilent, null);
            Check(legSoft < 0.0, string.Format(CultureInfo.InvariantCulture, "Legacy keeps [-25,0) card locked < 0 (got={0:F2})", legSoft));
            Check(neuSoft > 0.0, string.Format(CultureInfo.InvariantCulture, "Neural mode lifts [-25,0) card positive (pre={0:F2}, nn={1:F2}, final={2:F2})", preSoft, DeckSynergyEvaluator.LastNnCardScore, neuSoft));
        }
        else
        {
            Check(false, string.Format(CultureInfo.InvariantCulture, "Precondition: expected preSoft in [-25,0), got FNP={0:F2}, GF={1:F2}", preFnp, preGf));
        }

        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", "neural");
        double neuCurse = DeckSynergyEvaluator.ScoreCardDraft(cCurse, bloatedSilent, null);
        Check(neuCurse <= -40.0 && Math.Abs(DeckSynergyEvaluator.LastNnCardScore) < 1e-9,
            string.Format(CultureInfo.InvariantCulture, "Curse fatal veto cannot flip and skips neural residual (final={0:F2}, nn={1:F2})", neuCurse, DeckSynergyEvaluator.LastNnCardScore));

        // 5. Attribution JSON formatting & ResolveSeedForRun
        string attrJson = MacroTraceRecorder.BuildAttributionFieldsJson(31.25, 14.50, 9.50, 5.00, 18);
        Check(attrJson.Contains("\"static_score\":31.25") && attrJson.Contains("\"nn_score\":14.50")
            && attrJson.Contains("\"ds_delta\":9.50") && attrJson.Contains("\"ca_delta\":5.00")
            && attrJson.Contains("\"deck_size\":18"),
            "BuildAttributionFieldsJson formats all 5 required keys: " + attrJson);

        Environment.SetEnvironmentVariable("AITEAMMATE_SEED_BASE", "1000");
        int nSeed;
        string sSeed = HeadlessClimbRuntime.ResolveSeedForRun(out nSeed);
        Check(sSeed == "1000" && nSeed == 1000, string.Format("ResolveSeedForRun reads AITEAMMATE_SEED_BASE=1000 (got={0})", sSeed));
        Environment.SetEnvironmentVariable("AITEAMMATE_SEED_BASE", null);
        string sSeedNull = HeadlessClimbRuntime.ResolveSeedForRun(out nSeed);
        Check(sSeedNull == null, "ResolveSeedForRun returns null when AITEAMMATE_SEED_BASE is unset");

        Environment.SetEnvironmentVariable("AITEAMMATE_DRAFT_MODE", null);
        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5244Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5244Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5244Runner.runtimeconfig.json")
    with open(cs_path, "w", encoding="utf-8") as fh:
        fh.write(CS_TEST)
    refs = [f"/r:{os.path.join(STS2_DIR, r)}" for r in (
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll",
        "System.Runtime.dll", "System.Collections.dll", "System.Console.dll",
        "System.IO.dll", "System.IO.FileSystem.dll", "GodotSharp.dll", "sts2.dll", "0Harmony.dll"
    )]
    refs.append(f"/r:{MOD_DLL}")
    subprocess.run([CSC, "/nostdlib", "/noconfig", "/nowarn:1685,1701,1702", "/target:exe", f"/out:{exe_path}"] + refs + [cs_path], check=True)
    with open(rc_path, "w", encoding="utf-8") as fh:
        json.dump({
            "runtimeOptions": {
                "tfm": "net9.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "9.0.0"},
                "rollForward": "LatestMajor",
            }
        }, fh)
    dotnet = r"C:\Program Files\dotnet\dotnet.exe"
    proc = subprocess.run([dotnet, "exec", "--additionalprobingpath", STS2_DIR, "--additionalprobingpath", os.path.dirname(MOD_DLL), exe_path], check=False)
    for tmp in (cs_path, exe_path, rc_path):
        try:
            os.remove(tmp)
        except OSError:
            pass
    return proc.returncode


if __name__ == "__main__":
    test_python_tools()
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_244.py")
