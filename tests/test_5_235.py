#!/usr/bin/env python3
"""Directive #5.235 unit tests:
1. compute_party_size_balance_weights & compute_party_size_norm.
2. NumPy vs pure-Python parity (< 1e-5) for new dimensions across
   CombatCrossAttn (v4, ctx=9, rho=57), DeepSets (v2, ctx=11, rho=139), CrossAttn (v2, ctx=11, rho=83).
3. C# backwards/forwards compatibility (v4/v3/v2 CombatCrossAttn, v2/v1 DeepSets, v2/v1 CrossAttnDraft)
   plus 2P vs 4P context feature sensitivity.
"""

import json
import os
import random
import subprocess
import sys

REPO = r"F:\dev\AiTeammate"
SCRIPTS_DIR = os.path.join(REPO, "scripts")
RL_DIR = os.path.join(SCRIPTS_DIR, "rl_worker")
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

for p in (SCRIPTS_DIR, RL_DIR):
    if p not in sys.path:
        sys.path.insert(0, p)

import train_from_traces as tft
import train_combat_cross_attn as tcca_cbt
import train_deepsets_draft as tds
import train_cross_attn_draft as tca


def assert_true(cond, msg):
    if not cond:
        raise AssertionError(msg)


def test_party_balance_weights_and_context():
    assert_true(abs(tft.compute_party_size_norm(2) - 0.0) < 1e-9, "2P norm != 0.0")
    assert_true(abs(tft.compute_party_size_norm(3) - 0.5) < 1e-9, "3P norm != 0.5")
    assert_true(abs(tft.compute_party_size_norm(4) - 1.0) < 1e-9, "4P norm != 1.0")
    assert_true(abs(tft.compute_party_size_norm(None) - 0.0) < 1e-9, "default norm != 0.0")

    # Imbalanced 2P/3P/4P with rare 3P capped by max_w=2.0 before mean normalization
    ps = [2] * 20 + [3] * 1 + [4] * 79
    ws = tft.compute_party_size_balance_weights(ps, min_w=0.5, max_w=2.0)
    assert_true(len(ws) == len(ps), "weight len mismatch")
    assert_true(abs(sum(ws) / len(ws) - 1.0) < 1e-6, f"mean weight != 1.0: {sum(ws)/len(ws)}")
    # 2P samples get boosted relative to dominant 4P samples
    assert_true(ws[0] > ws[-1], "minority 2P must outweigh majority 4P")
    # 3P weight is capped at max_w/min_w ratio <= 4.0 (clamped before normalization)
    assert_true(ws[20] / ws[-1] <= 4.0 + 1e-6, "clamp ratio exceeded")

    ctx_2p = tds.extract_context(1, 5, 12, 12, 0.9, 0.9, False, False, False, "IRONCLAD", party_size=2)
    ctx_4p = tds.extract_context(1, 5, 12, 12, 0.9, 0.9, False, False, False, "IRONCLAD", party_size=4)
    assert_true(len(ctx_2p) == 11 and len(ctx_4p) == 11, "DeepSets ctx len != 11")
    assert_true(ctx_2p[10] == 0.0 and ctx_4p[10] == 1.0, "DeepSets ctx[10] party_size_norm mismatch")
    print("[PASS] compute_party_size_balance_weights & extract_context party_size_norm")


def test_numpy_vs_python_parity():
    assert_true(tcca_cbt.VERSION == 4 and tcca_cbt.CTX_DIM == 9 and tcca_cbt.RHO_IN_DIM == 57, "CombatCrossAttn v4 dims")
    assert_true(tds.VERSION == 2 and tds.CTX_DIM == 11 and tds.RHO_IN == 139, "DeepSets v2 dims")
    assert_true(tca.VERSION == 2 and tca.CTX_DIM == 11 and tca.RHO_IN_DIM == 83, "CrossAttn v2 dims")

    if not (tcca_cbt.HAS_NUMPY and tds._HAS_NUMPY and tca._HAS_NUMPY):
        print("[SKIP] numpy unavailable; skipping NumPy vs Python parity checks")
        return

    import numpy as np
    rng = random.Random(5235)

    # 1. CombatCrossAttn v4 parity
    net_cbt = tcca_cbt.init_net(monster_vocab_size=5, seed=5235)
    # Force non-zero head so output isn't identically 0 during parity test
    net_cbt["w_rho2"] = [rng.uniform(-0.2, 0.2) for _ in range(tcca_cbt.RHO_H1)]
    s_cbt = {
        "q_feats": [[rng.uniform(0.0, 1.0) for _ in range(tcca_cbt.Q_NUM_DIM)] for _ in range(3)],
        "q_chars": [1, 2, 4],
        "k_feats": [[rng.uniform(0.0, 1.0) for _ in range(tcca_cbt.K_NUM_DIM)] for _ in range(2)],
        "k_monsters": [1, 3],
        "ctx": [rng.uniform(0.0, 1.0) for _ in range(tcca_cbt.CTX_DIM)],
        "y": 0.4,
        "w": 1.2,
    }
    p_py, _ = tcca_cbt.forward_sample(net_cbt, s_cbt)
    p_np = tcca_cbt.forward_sample_numpy(net_cbt, s_cbt)
    assert_true(abs(p_py - p_np) < 1e-5, f"CombatCrossAttn v4 fwd err={abs(p_py - p_np)}")

    # 2. DeepSets v2 forward & grad parity
    net_ds = tds.init_net(5235)
    s_ds = [{
        "self": [[rng.uniform(0.0, 1.0) for _ in range(tds.CARD_DIM)] for _ in range(4)],
        "ally": [[rng.uniform(0.0, 1.0) for _ in range(tds.CARD_DIM)] for _ in range(3)],
        "relics": [[rng.uniform(0.0, 1.0) for _ in range(tds.RELIC_DIM)] for _ in range(2)],
        "ctx": [rng.uniform(0.0, 1.0) for _ in range(tds.CTX_DIM)],
        "y": -0.3,
        "w": 1.1,
    }]
    net_ds_np = tds.net_to_np(net_ds)
    pk_ds = tds.pack_deepsets_batch(s_ds)
    pds_np, cds_np = tds.forward_batch_np(net_ds_np, pk_ds)
    pds_py, cds_py = tds.forward_sample(net_ds, s_ds[0])
    assert_true(abs(pds_py - float(pds_np[0])) < 1e-5, f"DeepSets v2 fwd err={abs(pds_py - float(pds_np[0]))}")
    gds_py = tds.zero_grad()
    tds.backprop_sample(net_ds, s_ds[0], gds_py, cds_py, 1.0)
    gds_np = tds.zero_grad_np(net_ds_np)
    tds.backprop_batch_np(net_ds_np, pk_ds, cds_np, gds_np, np.array([1.0]))
    for k in net_ds:
        err = float(np.max(np.abs(np.array(gds_py[k]) - gds_np[k])))
        assert_true(err < 1e-5, f"DeepSets v2 grad err on {k}={err}")

    # 3. CrossAttn Draft v2 forward & grad parity
    net_ca = tca.init_net(5235)
    s_ca = [{
        "q": [rng.uniform(0.0, 1.0) for _ in range(tca.TOKEN_DIM)],
        "ents": [[rng.uniform(0.0, 1.0) for _ in range(tca.TOKEN_DIM)] for _ in range(5)],
        "ctx": [rng.uniform(0.0, 1.0) for _ in range(tca.CTX_DIM)],
        "y": 0.25,
        "w": 1.0,
    }]
    net_ca_np = tca.net_to_np(net_ca)
    pk_ca = tca.pack_cross_attn_batch(s_ca)
    pca_np, _ = tca.forward_batch_np(net_ca_np, pk_ca)
    pca_py, _ = tca.forward_sample(net_ca, s_ca[0])
    assert_true(abs(pca_py - float(pca_np[0])) < 1e-5, f"CrossAttn v2 fwd err={abs(pca_py - float(pca_np[0]))}")
    gca_py = tca.zero_grad()
    tca.backprop_sample(net_ca, s_ca[0], gca_py, 1.0)
    gca_np = tca.zero_grad_np(net_ca_np)
    tca.backprop_batch_np(net_ca_np, pk_ca, gca_np, np.array([1.0]))
    for k in net_ca:
        err = float(np.max(np.abs(np.array(gca_py[k]).reshape(gca_np[k].shape) - gca_np[k])))
        assert_true(err < 1e-5, f"CrossAttn v2 grad err on {k}={err}")

    print("[PASS] NumPy vs pure-Python parity < 1e-5 across CombatCrossAttn v4 / DeepSets v2 / CrossAttn v2")


CS_TEST = r"""
using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using AiTeammate;

public static class Test5235Runner
{
    private static int _pass = 0;
    private static int _fail = 0;

    static Test5235Runner()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            string p = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(p)) return Assembly.LoadFrom(p);
            return null;
        };
    }

    private static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[PASS] " + msg); }
        else { _fail++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static string OnesArray(int count, float val)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append('[');
        for (int i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(val.ToString("G", CultureInfo.InvariantCulture));
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string BuildCombatCrossAttnJson(int ver, int wr1Len, float partyColVal)
    {
        StringBuilder wr1 = new StringBuilder("[");
        int cols = wr1Len / CombatCrossAttnReranker5_226.RhoH1;
        for (int r = 0; r < CombatCrossAttnReranker5_226.RhoH1; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (r > 0 || c > 0) wr1.Append(',');
                float v = (c == cols - 1 && cols == 57) ? partyColVal : 0.05f;
                wr1.Append(v.ToString("G", CultureInfo.InvariantCulture));
            }
        }
        wr1.Append(']');
        return "{\"combat_cross_attn_version\":" + ver +
               ",\"alpha\":45.0,\"scale\":1.0,\"monster_vocab\":[\"<UNK>\",\"MONSTER.JAW_WORM\"]" +
               ",\"w_q\":" + OnesArray(24 * 24, 0.02f) +
               ",\"b_q\":" + OnesArray(24, 0.0f) +
               ",\"w_k\":" + OnesArray(24 * 24, 0.02f) +
               ",\"b_k\":" + OnesArray(24, 0.0f) +
               ",\"w_v\":" + OnesArray(24 * 24, 0.02f) +
               ",\"b_v\":" + OnesArray(24, 0.0f) +
               ",\"w_rho1\":" + wr1.ToString() +
               ",\"b_rho1\":" + OnesArray(32, 0.1f) +
               ",\"w_rho2\":" + OnesArray(32, 0.1f) +
               ",\"b_rho2\":[0.0]" +
               ",\"w_rho2_cls\":" + OnesArray(7 * 32, 0.0f) +
               ",\"b_rho2_cls\":" + OnesArray(7, 0.0f) +
               ",\"char_emb\":" + OnesArray(7 * 8, 0.1f) +
               ",\"monster_emb\":" + OnesArray(2 * 8, 0.1f) +
               "}";
    }

    private static string BuildDeepSetsJson(int ver, int wr1Len, float partyColVal)
    {
        StringBuilder wr1 = new StringBuilder("[");
        int cols = wr1Len / DeckDeepSetsEvaluator5_195.RhoH1;
        for (int o = 0; o < DeckDeepSetsEvaluator5_195.RhoH1; o++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (o > 0 || c > 0) wr1.Append(',');
                float v = (c == cols - 1 && cols == 139) ? partyColVal : 0.01f;
                wr1.Append(v.ToString("G", CultureInfo.InvariantCulture));
            }
        }
        wr1.Append(']');
        return "{\"deepsets_version\":" + ver +
               ",\"alpha\":25.0,\"scale\":1.0" +
               ",\"w_card\":" + OnesArray(24 * 18, 0.02f) +
               ",\"b_card\":" + OnesArray(24, 0.0f) +
               ",\"w_relic\":" + OnesArray(16 * 12, 0.02f) +
               ",\"b_relic\":" + OnesArray(16, 0.0f) +
               ",\"w_rho1\":" + wr1.ToString() +
               ",\"b_rho1\":" + OnesArray(64, 0.1f) +
               ",\"w_rho2\":" + OnesArray(32 * 64, 0.01f) +
               ",\"b_rho2\":" + OnesArray(32, 0.05f) +
               ",\"w_rho3\":" + OnesArray(32, 0.1f) +
               ",\"b_rho3\":[0.0]}";
    }

    private static string BuildCrossAttnDraftJson(int ver, int wr1Len, float partyColVal)
    {
        StringBuilder wr1 = new StringBuilder("[");
        int cols = wr1Len / CrossAttnDraftEvaluator5_208.RhoH1;
        for (int o = 0; o < CrossAttnDraftEvaluator5_208.RhoH1; o++)
        {
            for (int c = 0; c < cols; c++)
            {
                if (o > 0 || c > 0) wr1.Append(',');
                float v = (c == cols - 1 && cols == 83) ? partyColVal : 0.01f;
                wr1.Append(v.ToString("G", CultureInfo.InvariantCulture));
            }
        }
        wr1.Append(']');
        return "{\"cross_attn_version\":" + ver +
               ",\"alpha\":18.0,\"scale\":1.0" +
               ",\"w_q\":" + OnesArray(24 * 22, 0.02f) +
               ",\"b_q\":" + OnesArray(24, 0.0f) +
               ",\"w_k\":" + OnesArray(24 * 22, 0.02f) +
               ",\"b_k\":" + OnesArray(24, 0.0f) +
               ",\"w_v\":" + OnesArray(24 * 22, 0.02f) +
               ",\"b_v\":" + OnesArray(24, 0.0f) +
               ",\"w_rho1\":" + wr1.ToString() +
               ",\"b_rho1\":" + OnesArray(64, 0.1f) +
               ",\"w_rho2\":" + OnesArray(32 * 64, 0.01f) +
               ",\"b_rho2\":" + OnesArray(32, 0.05f) +
               ",\"w_rho3\":" + OnesArray(32, 0.1f) +
               ",\"b_rho3\":[0.0]}";
    }

    public static int Main(string[] args)
    {
        // 1. C# party_size_norm alignment + ExtractContextFeatures 2P vs 4P sensitivity
        float[] ctx2p = new float[DeckDeepSetsEvaluator5_195.CtxDim];
        float[] ctx4p = new float[DeckDeepSetsEvaluator5_195.CtxDim];
        DeckDeepSetsEvaluator5_195.ExtractContextFeatures(1, 5, 12, 12, 0.9, 0.9, false, false, false, "IRONCLAD", 2, ctx2p);
        DeckDeepSetsEvaluator5_195.ExtractContextFeatures(1, 5, 12, 12, 0.9, 0.9, false, false, false, "IRONCLAD", 4, ctx4p);
        Check(Math.Abs(ctx2p[10] - 0.0f) < 1e-6f && Math.Abs(ctx4p[10] - 1.0f) < 1e-6f,
            "ExtractContextFeatures encodes 2P=0.0 and 4P=1.0 in ctx[10]");

        // 2. CombatCrossAttnReranker5_226: legacy v3 & new v4 load + 2P vs 4P diff on v4
        float[] q = new float[CombatCrossAttnReranker5_226.QDim * 2];
        float[] k = new float[CombatCrossAttnReranker5_226.KDim];
        for (int i = 0; i < q.Length; i++) q[i] = 0.2f;
        for (int i = 0; i < k.Length; i++) k[i] = 0.2f;
        float[] cbtCtx2p = new float[] { 0.2f, 0.5f, 0.1f, 0.0f, 0f, 0.1f, 0.3f, 0f, 0.0f };
        float[] cbtCtx4p = new float[] { 0.2f, 1.0f, 0.1f, 0.0f, 0f, 0.1f, 0.3f, 0f, 1.0f };

        Check(CombatCrossAttnReranker5_226.LoadFromJsonStringForTest(BuildCombatCrossAttnJson(3, 32 * 56, 0f)),
            "CombatCrossAttn backwards-compatible load v3 (56 cols)");
        double v3Out2 = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, k, 1, new float[] { 0.2f, 0.5f, 0.1f, 0.0f, 0f, 0.1f, 0.3f, 0f, 0f }, 1);
        double v3Out4 = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, k, 1, new float[] { 0.2f, 0.5f, 0.1f, 0.0f, 0f, 0.1f, 0.3f, 0f, 1f }, 1);
        Check(Math.Abs(v3Out2 - v3Out4) < 1e-9, "CombatCrossAttn v3 zero-pads col 57 (ignores ctx[8])");

        Check(CombatCrossAttnReranker5_226.LoadFromJsonStringForTest(BuildCombatCrossAttnJson(4, 32 * 57, 0.4f)),
            "CombatCrossAttn forward-compatible load v4 (57 cols)");
        double v4Out2 = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, k, 1, cbtCtx2p, 1);
        double v4Out4 = CombatCrossAttnReranker5_226.ForwardRaw(q, 2, k, 1, cbtCtx4p, 1);
        Check(Math.Abs(v4Out2 - v4Out4) > 1e-4, "CombatCrossAttn v4 responds cleanly to 2P vs 4P ctx[8]");

        // 3. DeckDeepSetsEvaluator5_195: legacy v1 (138 cols, 10-dim ctx) & new v2 (139 cols, 11-dim ctx)
        float[][] dsSelf = new float[][] { new float[18] };
        float[][] dsAlly = new float[][] { new float[18] };
        float[][] dsRel = new float[][] { new float[12] };
        Check(DeckDeepSetsEvaluator5_195.LoadFromJsonStringForTest(BuildDeepSetsJson(1, 64 * 138, 0f)),
            "DeckDeepSets backwards-compatible load v1 (138 cols)");
        double dsV1Out;
        Check(DeckDeepSetsEvaluator5_195.ForwardDeckRaw(dsSelf, 1, dsAlly, 1, dsRel, 1, new float[10], out dsV1Out),
            "DeckDeepSets v1 accepts legacy 10-dim ctx");

        Check(DeckDeepSetsEvaluator5_195.LoadFromJsonStringForTest(BuildDeepSetsJson(2, 64 * 139, 0.5f)),
            "DeckDeepSets load v2 (139 cols)");
        double dsV2_2p, dsV2_4p;
        Check(DeckDeepSetsEvaluator5_195.ForwardDeckRaw(dsSelf, 1, dsAlly, 1, dsRel, 1, ctx2p, out dsV2_2p)
            && DeckDeepSetsEvaluator5_195.ForwardDeckRaw(dsSelf, 1, dsAlly, 1, dsRel, 1, ctx4p, out dsV2_4p)
            && Math.Abs(dsV2_2p - dsV2_4p) > 1e-4,
            "DeckDeepSets v2 produces distinct values for 2P vs 4P ctx[10]");

        // 4. CrossAttnDraftEvaluator5_208: legacy v1 (82 cols, 10-dim ctx) & new v2 (83 cols, 11-dim ctx)
        float[] caQ = new float[22];
        float[] caE = new float[22];
        Check(CrossAttnDraftEvaluator5_208.LoadFromJsonStringForTest(BuildCrossAttnDraftJson(1, 64 * 82, 0f)),
            "CrossAttnDraft backwards-compatible load v1 (82 cols)");
        double caV1Out;
        Check(CrossAttnDraftEvaluator5_208.ForwardRaw(caQ, caE, 1, new float[10], out caV1Out),
            "CrossAttnDraft v1 accepts legacy 10-dim ctx");

        Check(CrossAttnDraftEvaluator5_208.LoadFromJsonStringForTest(BuildCrossAttnDraftJson(2, 64 * 83, 0.5f)),
            "CrossAttnDraft load v2 (83 cols)");
        double caV2_2p, caV2_4p;
        Check(CrossAttnDraftEvaluator5_208.ForwardRaw(caQ, caE, 1, ctx2p, out caV2_2p)
            && CrossAttnDraftEvaluator5_208.ForwardRaw(caQ, caE, 1, ctx4p, out caV2_4p)
            && Math.Abs(caV2_2p - caV2_4p) > 1e-4,
            "CrossAttnDraft v2 produces distinct values for 2P vs 4P ctx[10]");

        Console.WriteLine(string.Format("RESULT: pass={0} fail={1}", _pass, _fail));
        return _fail == 0 ? 0 : 1;
    }
}
"""


def run_cs_tests():
    scratch_bin = os.path.join(REPO, "scratch", "bin")
    os.makedirs(scratch_bin, exist_ok=True)
    cs_path = os.path.join(scratch_bin, "Test5235Runner.cs")
    exe_path = os.path.join(scratch_bin, "Test5235Runner.exe")
    rc_path = os.path.join(scratch_bin, "Test5235Runner.runtimeconfig.json")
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
    test_party_balance_weights_and_context()
    test_numpy_vs_python_parity()
    rc = run_cs_tests()
    if rc != 0:
        raise SystemExit(rc)
    print("[ALL PASS] test_5_235.py")
