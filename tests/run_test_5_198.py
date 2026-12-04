import json
import math
import os
import shutil
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
WEIGHTS_MOD = os.path.join(REPO, "mod", "deepsets_draft_weights.json")
WEIGHTS_GAME = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate\deepsets_draft_weights.json"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
SRC_RC = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\scratch\test_battle_trace_unit.runtimeconfig.json"

sys.path.insert(0, os.path.join(REPO, "scripts", "rl_worker"))
import train_deepsets_draft as tds  # noqa: E402


def unflatten_net(payload):
    w_card = [
        payload["w_card"][i * tds.CARD_DIM : (i + 1) * tds.CARD_DIM]
        for i in range(tds.CARD_HIDDEN)
    ]
    w_relic = [
        payload["w_relic"][i * tds.RELIC_DIM : (i + 1) * tds.RELIC_DIM]
        for i in range(tds.RELIC_HIDDEN)
    ]
    w_rho1 = [
        payload["w_rho1"][i * tds.RHO_IN : (i + 1) * tds.RHO_IN]
        for i in range(tds.RHO_H1)
    ]
    w_rho2 = [
        payload["w_rho2"][i * tds.RHO_H1 : (i + 1) * tds.RHO_H1]
        for i in range(tds.RHO_H2)
    ]
    return {
        "w_card": w_card,
        "b_card": list(payload["b_card"]),
        "w_relic": w_relic,
        "b_relic": list(payload["b_relic"]),
        "w_rho1": w_rho1,
        "b_rho1": list(payload["b_rho1"]),
        "w_rho2": w_rho2,
        "b_rho2": list(payload["b_rho2"]),
        "w_rho3": list(payload["w_rho3"]),
        "b_rho3": list(payload["b_rho3"]),
    }


passed = 0
failed = 0


def check(cond, msg):
    global passed, failed
    if cond:
        passed += 1
        print("[PASS] " + msg)
    else:
        failed += 1
        print("[FAIL] " + msg)


# 1. Check weights file metrics (battles_with_relics > 0, w_relic_l2_norm > 0)
check(os.path.exists(WEIGHTS_MOD), "mod/deepsets_draft_weights.json exists")
check(os.path.exists(WEIGHTS_GAME), "mods/AiTeammate/deepsets_draft_weights.json exists")
payload = json.load(open(WEIGHTS_MOD, "r", encoding="utf-8"))
metrics = payload.get("metrics", {})
b_relics = metrics.get("battles_with_relics", 0)
w_relic_l2 = metrics.get("w_relic_l2_norm", 0.0)
check(b_relics > 0, f"metrics.battles_with_relics > 0 (got {b_relics})")
check(w_relic_l2 > 0.0, f"metrics.w_relic_l2_norm > 0 (got {w_relic_l2})")

# 2. Compute Python golden values for upgrade, removal, relic marginal dV
net = unflatten_net(payload)
gs = payload["golden_samples"][0]
self_cards = gs["self"] if gs["self"] else [tds.extract_card_features("CARD.STRIKE_SILENT+0", {})]
ally_cards = gs["ally"]
relics = gs["relics"]
ctx = gs["ctx"]
base_sample = {"self": self_cards, "ally": ally_cards, "relics": relics, "ctx": ctx}
v_base, _ = tds.forward_sample(net, base_sample)

# Upgrade index 0 -> upgraded version
upg_feat = list(self_cards[0])
upg_feat[5] = 1.0
upg_feat[8] = min(1.0, upg_feat[8] + 0.075)
upg_sample = {"self": [upg_feat] + list(self_cards[1:]), "ally": ally_cards, "relics": relics, "ctx": ctx}
v_upg, _ = tds.forward_sample(net, upg_sample)
py_dv_upg = v_upg - v_base

# Remove index 0
if len(self_cards) > 1:
    rem_sample = {"self": list(self_cards[1:]), "ally": ally_cards, "relics": relics, "ctx": ctx}
    v_rem, _ = tds.forward_sample(net, rem_sample)
    py_dv_rem = v_rem - v_base
else:
    py_dv_rem = 0.0

# Add relic LANTERN
cand_relic = tds.extract_relic_features("RELIC.LANTERN")
rel_sample = {"self": self_cards, "ally": ally_cards, "relics": list(relics) + [cand_relic], "ctx": ctx}
v_rel, _ = tds.forward_sample(net, rel_sample)
py_dv_rel = v_rel - v_base

with tempfile.TemporaryDirectory() as tmp:
    golden_json = os.path.join(tmp, "golden_5198.json")
    with open(golden_json, "w", encoding="utf-8") as fh:
        json.dump({
            "self": self_cards,
            "ally": ally_cards,
            "relics": relics,
            "ctx": ctx,
            "upg_feat": upg_feat,
            "cand_relic": cand_relic,
            "py_dv_upg": py_dv_upg,
            "py_dv_rem": py_dv_rem,
            "py_dv_rel": py_dv_rel,
        }, fh, separators=(",", ":"))

    cs_src = os.path.join(tmp, "Test5198.cs")
    cs_exe = os.path.join(tmp, "Test5198.exe")
    with open(cs_src, "w", encoding="utf-8") as fh:
        fh.write(r'''using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.ValueProps;

class Test5198
{
    static int Passed = 0, Failed = 0;
    static void Assert(bool cond, string msg)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + msg); }
        else { Failed++; Console.WriteLine("[FAIL] " + msg); }
    }

    static float[][] ReadMat(string json, string key, int cols)
    {
        string tag = "\"" + key + "\":[[";
        int idx = json.IndexOf(tag, StringComparison.Ordinal);
        if (idx < 0)
        {
            string emptyTag = "\"" + key + "\":[]";
            if (json.IndexOf(emptyTag, StringComparison.Ordinal) >= 0) return new float[0][];
            return new float[0][];
        }
        int s = idx + tag.Length - 2;
        int depth = 0, e = s;
        while (e < json.Length)
        {
            if (json[e] == '[') depth++;
            else if (json[e] == ']') { depth--; if (depth == 0) break; }
            e++;
        }
        string body = json.Substring(s, e - s);
        var rows = new List<float[]>();
        int p = 1;
        while (p < body.Length)
        {
            int rb = body.IndexOf('[', p);
            if (rb < 0) break;
            int re = body.IndexOf(']', rb);
            if (re < 0) break;
            string[] parts = body.Substring(rb + 1, re - rb - 1).Split(',');
            float[] arr = new float[cols];
            for (int i = 0; i < Math.Min(cols, parts.Length); i++)
            {
                float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out arr[i]);
            }
            rows.Add(arr);
            p = re + 1;
        }
        return rows.ToArray();
    }

    static float[] ReadVec(string json, string key, int len)
    {
        string tag = "\"" + key + "\":[";
        int idx = json.IndexOf(tag, StringComparison.Ordinal);
        int s = idx + tag.Length;
        int e = json.IndexOf(']', s);
        string[] parts = json.Substring(s, e - s).Split(',');
        float[] arr = new float[len];
        for (int i = 0; i < Math.Min(len, parts.Length); i++)
            float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out arr[i]);
        return arr;
    }

    static double ReadScalar(string json, string key)
    {
        string tag = "\"" + key + "\":";
        int idx = json.IndexOf(tag, StringComparison.Ordinal);
        int s = idx + tag.Length;
        int e = s;
        while (e < json.Length && json[e] != ',' && json[e] != '}') e++;
        double v;
        double.TryParse(json.Substring(s, e - s).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        return v;
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        for (Type t = obj.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
        }
    }

    static CardModel MakeCard(Type cardType, string entry, CardType ct, int cost, int dmg, int blk, Player owner)
    {
        var card = (CardModel)FormatterServices.GetUninitializedObject(cardType);
        SetFieldOrProp(card, "<Id>k__BackingField", new ModelId("CARD", entry));
        SetFieldOrProp(card, "<Type>k__BackingField", ct);
        SetFieldOrProp(card, "_type", ct);
        SetFieldOrProp(card, "<Owner>k__BackingField", owner);
        var dv = new List<DynamicVar>();
        if (dmg > 0) dv.Add(new DamageVar(dmg, ValueProp.Move));
        if (blk > 0) dv.Add(new BlockVar(blk, ValueProp.Move));
        var ds = new DynamicVarSet(dv.ToArray());
        SetFieldOrProp(card, "_dynamicVars", ds);
        SetFieldOrProp(card, "<DynamicVars>k__BackingField", ds);
        var ec = (CardEnergyCost)FormatterServices.GetUninitializedObject(typeof(CardEnergyCost));
        SetFieldOrProp(ec, "_base", cost);
        SetFieldOrProp(card, "_energyCost", ec);
        return card;
    }

    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e) {
            if (e.Name.StartsWith("AiTeammate")) return Assembly.LoadFrom(@"''' + MOD_DLL.replace("\\", "\\\\") + r'''");
            return null;
        };
        return Run(args);
    }

    static int Run(string[] args)
    {
        string weightsPath = args[0];
        string goldenPath = args[1];

        // Fail-open when unloaded
        Environment.SetEnvironmentVariable("AITEAMMATE_DEEPSETS_WEIGHTS", @"Z:\nonexistent_5198.json");
        DeckDeepSetsEvaluator5_195.LoadFromPath(@"Z:\nonexistent_5198.json", false);
        Assert(!DeckDeepSetsEvaluator5_195.IsLoaded, "Fail-open: IsLoaded is false when weights missing");
        Assert(MacroDeepSets5_198.ScoreUpgradeMarginalResidual(null, null, null) == 0.0, "Fail-open: Upgrade returns 0.0");
        Assert(MacroDeepSets5_198.ScoreRemovalMarginalResidual(null, null, null) == 0.0, "Fail-open: Removal returns 0.0");
        Assert(MacroDeepSets5_198.ScoreRelicMarginalResidual("LANTERN", null, null) == 0.0, "Fail-open: Relic returns 0.0");
        Environment.SetEnvironmentVariable("AITEAMMATE_DEEPSETS_WEIGHTS", weightsPath);

        bool loaded = DeckDeepSetsEvaluator5_195.LoadFromPath(weightsPath, true);
        Assert(loaded && DeckDeepSetsEvaluator5_195.IsLoaded, "Loaded real deepsets_draft_weights.json");

        string gj = File.ReadAllText(goldenPath);
        float[][] selfM = ReadMat(gj, "self", 18);
        float[][] allyM = ReadMat(gj, "ally", 18);
        float[][] relM = ReadMat(gj, "relics", 12);
        float[] ctx = ReadVec(gj, "ctx", 10);
        float[] upgF = ReadVec(gj, "upg_feat", 18);
        float[] candRel = ReadVec(gj, "cand_relic", 12);
        double pyUpg = ReadScalar(gj, "py_dv_upg");
        double pyRem = ReadScalar(gj, "py_dv_rem");
        double pyRel = ReadScalar(gj, "py_dv_rel");

        double csUpg, csRem, csRel;
        bool okUpg = MacroDeepSets5_198.UpgradeMarginalFromRaw(selfM, selfM.Length, allyM, allyM.Length, relM, relM.Length, ctx, 0, upgF, out csUpg);
        bool okRem = MacroDeepSets5_198.RemovalMarginalFromRaw(selfM, selfM.Length, allyM, allyM.Length, relM, relM.Length, ctx, 0, out csRem);
        bool okRel = MacroDeepSets5_198.RelicMarginalFromRaw(selfM, selfM.Length, allyM, allyM.Length, relM, relM.Length, ctx, candRel, out csRel);

        Assert(okUpg && Math.Abs(csUpg - pyUpg) < 1e-5,
            string.Format(CultureInfo.InvariantCulture, "Python<->C# Upgrade golden err < 1e-5 (err={0:E2})", Math.Abs(csUpg - pyUpg)));
        Assert(okRem && Math.Abs(csRem - pyRem) < 1e-5,
            string.Format(CultureInfo.InvariantCulture, "Python<->C# Removal golden err < 1e-5 (err={0:E2})", Math.Abs(csRem - pyRem)));
        Assert(okRel && Math.Abs(csRel - pyRel) < 1e-5,
            string.Format(CultureInfo.InvariantCulture, "Python<->C# Relic golden err < 1e-5 (err={0:E2})", Math.Abs(csRel - pyRel)));

        // Warmup JIT before latency measurement (< 0.10ms per call across 2000 iterations)
        for (int i = 0; i < 20; i++)
        {
            MacroDeepSets5_198.UpgradeMarginalFromRaw(selfM, selfM.Length, allyM, allyM.Length, relM, relM.Length, ctx, 0, upgF, out csUpg);
            MacroDeepSets5_198.RemovalMarginalFromRaw(selfM, selfM.Length, allyM, allyM.Length, relM, relM.Length, ctx, 0, out csRem);
            MacroDeepSets5_198.RelicMarginalFromRaw(selfM, selfM.Length, allyM, allyM.Length, relM, relM.Length, ctx, candRel, out csRel);
        }
        int iters = 2000;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iters; i++) MacroDeepSets5_198.UpgradeMarginalFromRaw(selfM, selfM.Length, allyM, allyM.Length, relM, relM.Length, ctx, 0, upgF, out csUpg);
        sw.Stop();
        double msUpg = sw.Elapsed.TotalMilliseconds / iters;
        Assert(msUpg < 0.10, string.Format(CultureInfo.InvariantCulture, "Upgrade latency < 0.10ms (avg={0:F4}ms)", msUpg));

        sw.Restart();
        for (int i = 0; i < iters; i++) MacroDeepSets5_198.RemovalMarginalFromRaw(selfM, selfM.Length, allyM, allyM.Length, relM, relM.Length, ctx, 0, out csRem);
        sw.Stop();
        double msRem = sw.Elapsed.TotalMilliseconds / iters;
        Assert(msRem < 0.10, string.Format(CultureInfo.InvariantCulture, "Removal latency < 0.10ms (avg={0:F4}ms)", msRem));

        sw.Restart();
        for (int i = 0; i < iters; i++) MacroDeepSets5_198.RelicMarginalFromRaw(selfM, selfM.Length, allyM, allyM.Length, relM, relM.Length, ctx, candRel, out csRel);
        sw.Stop();
        double msRel = sw.Elapsed.TotalMilliseconds / iters;
        Assert(msRel < 0.10, string.Format(CultureInfo.InvariantCulture, "Relic latency < 0.10ms (avg={0:F4}ms)", msRel));

        // Guardrails: Curse > Basic Strike, zero-attacker/zero-blocker floor, and clamping +/-12 / +/-15
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", 50); SetFieldOrProp(c, "_maxHp", 70);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        var strike = MakeCard(typeof(StrikeSilent), "STRIKE_SILENT", CardType.Attack, 1, 6, 0, p);
        var defend = MakeCard(typeof(DefendSilent), "DEFEND_SILENT", CardType.Skill, 1, 0, 5, p);
        var curse = MakeCard(typeof(Clumsy), "CLUMSY", CardType.Curse, 0, 0, 0, p);

        double uCurse = DeckDietPolicy5_192.RemovalUrgency(true, false, false, false, 5, 5, 6, 5, "SILENT");
        double uStrike = DeckDietPolicy5_192.RemovalUrgency(false, false, true, false, 5, 5, 6, 5, "SILENT");
        Assert(uCurse - 12.0 > uStrike + 12.0, "Hard guardrail: Curse removal urgency (1000) strictly beats basic Strike (600) even under +/-12 residual");

        double uZeroAtk = DeckDietPolicy5_192.RemovalUrgency(false, false, true, false, 5, 5, 6, 5, "SILENT");
        double uZeroBlk = DeckDietPolicy5_192.RemovalUrgency(false, false, false, true, 5, 5, 6, 5, "SILENT");
        Assert(uZeroAtk == 0.0 && uZeroBlk == 0.0, "Hard guardrail: RemovalUrgency returns 0.0 at zero-attacker / zero-blocker floor");

        var deck = new List<CardModel> { strike, defend, curse, strike, defend, strike, defend };
        var deckPile = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(deckPile, "_cards", deck);
        SetFieldOrProp(deckPile, "<Cards>k__BackingField", deck);
        SetFieldOrProp(p, "<Deck>k__BackingField", deckPile);

        double liveUpg = MacroDeepSets5_198.ScoreUpgradeMarginalResidual(strike, p, null);
        double liveRem = MacroDeepSets5_198.ScoreRemovalMarginalResidual(strike, p, null);
        double liveRel = MacroDeepSets5_198.ScoreRelicMarginalResidual("LANTERN", p, null);
        Assert(Math.Abs(liveUpg) <= 12.0 && Math.Abs(liveRem) <= 12.0 && Math.Abs(liveRel) <= 15.0,
            "Residuals strictly clamped within +/-12 (upgrade/removal) and +/-15 (relic)");

        Console.WriteLine(string.Format("Summary: {0} passed, {1} failed", Passed, Failed));
        return Failed == 0 ? 0 : 1;
    }
}
''')
    refs = [
        os.path.join(STS2_DIR, "netstandard.dll"),
        os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
        os.path.join(STS2_DIR, "System.Runtime.dll"),
        os.path.join(STS2_DIR, "System.Collections.dll"),
        os.path.join(STS2_DIR, "System.Console.dll"),
        os.path.join(STS2_DIR, "System.Runtime.Serialization.Formatters.dll"),
        os.path.join(STS2_DIR, "sts2.dll"),
        MOD_DLL,
    ]
    cmd = [
        CSC, "/nostdlib", "/noconfig", "/target:exe", "/nowarn:1685,1701,1702",
        "/utf8output", "/codepage:65001", "/out:" + cs_exe,
    ] + ["/r:" + r for r in refs if os.path.exists(r)] + [cs_src]
    res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if res.returncode != 0:
        print(res.stdout)
        print(res.stderr)
        sys.exit(res.returncode)

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_198.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_198.runtimeconfig.json")
    try:
        shutil.copy2(cs_exe, tmp_exe)
        shutil.copy2(SRC_RC, tmp_rc)
        run = subprocess.run(["dotnet", tmp_exe, WEIGHTS_MOD, golden_json], text=True, encoding="utf-8", errors="replace")
        if run.returncode != 0:
            failed += 1
    finally:
        for p in (tmp_exe, tmp_rc):
            if os.path.exists(p):
                try:
                    os.remove(p)
                except Exception:
                    pass

print(f"Python+C# Summary: {passed} passed, {failed} failed")
sys.exit(0 if failed == 0 else 1)
