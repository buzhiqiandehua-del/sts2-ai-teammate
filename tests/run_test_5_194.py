import json
import os
import shutil
import subprocess
import sys
import tempfile

REPO = r"F:\dev\AiTeammate"
STS2_DIR = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
MOD_DLL = os.path.join(REPO, "mod", "AiTeammate.dll")
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
SRC_RC = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\scratch\test_battle_trace_unit.runtimeconfig.json"

sys.path.insert(0, os.path.join(REPO, "scripts", "rl_worker"))
import train_from_traces  # noqa: E402
import train_nnue_value  # noqa: E402

passed = 0
failed = 0


def check(cond, name):
    global passed, failed
    if cond:
        passed += 1
        print("[PASS] " + name)
    else:
        failed += 1
        print("[FAIL] " + name)


# ---------------------------------------------------------------------------
# 1. Python deduplication & HumanArchive scanning
# ---------------------------------------------------------------------------
with tempfile.TemporaryDirectory() as tmp:
    arch = os.path.join(tmp, "HumanArchive")
    os.makedirs(arch, exist_ok=True)
    b1 = {"ev": "battle_start", "battle_id": "aaaa1111", "players": [], "enemies": []}
    b2 = {"ev": "battle_start", "battle_id": "bbbb2222", "players": [], "enemies": []}
    b3 = {"ev": "battle_start", "battle_id": "cccc3333", "players": [], "enemies": []}

    p_top_dup = os.path.join(tmp, "battle-20261122-000001-aaaa1111.jsonl")
    p_arch_dup = os.path.join(arch, "battle-20261122-000001-aaaa1111.jsonl")
    p_top_only = os.path.join(tmp, "battle-20261122-000002-bbbb2222.jsonl")
    p_arch_only = os.path.join(arch, "battle-20261122-000003-cccc3333.jsonl")

    for p, obj in [(p_top_dup, b1), (p_arch_dup, b1), (p_top_only, b2), (p_arch_only, b3)]:
        with open(p, "w", encoding="utf-8") as fh:
            fh.write(json.dumps(obj) + "\n")

    dedup_a = train_from_traces.collect_dedup_battle_files(tmp)
    dedup_b = train_nnue_value.collect_dedup_battle_files(tmp)
    check(len(dedup_a) == 3 and p_arch_dup in dedup_a and p_top_dup not in dedup_a,
          "train_from_traces scans HumanArchive + deduplicates by battle_id (prefers HumanArchive)")
    check(len(dedup_b) == 3 and p_arch_dup in dedup_b and p_top_dup not in dedup_b,
          "train_nnue_value scans HumanArchive + deduplicates by battle_id (prefers HumanArchive)")

    # -----------------------------------------------------------------------
    # 2. turn_end_state preference, 11-dim new feature parsing & legacy fallback
    # -----------------------------------------------------------------------
    ev_end_battle = os.path.join(tmp, "battle-20261122-000004-dddd4444.jsonl")
    events_new = [
        {"ev": "battle_start", "battle_id": "dddd4444", "room_type": "EliteRoom",
         "players": [{"actor": "P1", "hp": 60, "max_hp": 80, "deck": ["STRIKE"] * 15, "potions": ["P1"]}],
         "enemies": [{"id": "GREMLIN_NOB", "hp": 90, "max_hp": 90}]},
        {"ev": "turn_start", "turn": 1, "actor": "P1", "actor_control": "human_local",
         "players": [{"actor": "P1", "hp": 60, "max_hp": 80, "block": 0, "energy": 3, "max_energy": 3, "hand": ["STRIKE"], "draw_n": 10, "disc_n": 0, "powers": []}],
         "enemies": [{"id": "GREMLIN_NOB", "hp": 90, "max_hp": 90, "block": 0, "powers": [], "intent_total_dmg": 14.0}]},
        {"ev": "turn_end_state", "turn": 1, "actor": "P1", "actor_control": "human_local",
         "players": [{"actor": "P1", "hp": 60, "max_hp": 80, "block": 12, "energy": 0, "max_energy": 3, "hand": [], "draw_n": 9, "disc_n": 3, "powers": [{"id": "STRENGTH", "amount": 2}]}],
         "enemies": [{"id": "GREMLIN_NOB", "hp": 72, "max_hp": 90, "block": 4, "powers": [{"id": "VULNERABLE", "amount": 2}], "intent_total_dmg": 18.0}],
         "osty_hp": 18, "osty_max_hp": 24, "orb_count": 2, "stars": 3, "exhaust_n": 4, "deck_n": 15,
         "cards_played_this_turn": 4, "block": 12, "energy": 0,
         "raw_incoming_dmg": 18.0, "net_incoming_dmg": 6.0, "is_lethal_incoming": 0, "is_lethal_available": 1,
         "act": 2, "room_tier": "Elite", "potions_held": 2,
         "ally_alive": 1, "ally_hp": 45, "ally_max_hp": 60, "ally_block": 8,
         "enemy_mech": {"slippery": 3, "hive": 1, "burrowed_block": 10, "skittish": 1, "illusion": 0, "asleep": 0, "hard_to_kill": 1}},
        {"ev": "end_turn", "turn": 1, "actor": "P1"},
        {"ev": "battle_end", "result": "win", "turns": 1, "final_players": [{"actor": "P1", "hp": 54}]},
    ]
    with open(ev_end_battle, "w", encoding="utf-8") as fh:
        for obj in events_new:
            fh.write(json.dumps(obj) + "\n")

    ev_legacy_battle = os.path.join(tmp, "battle-20261122-000005-eeee5555.jsonl")
    events_old = [
        {"ev": "battle_start", "battle_id": "eeee5555", "room_type": "CombatRoom",
         "players": [{"actor": "P1", "hp": 50, "max_hp": 80, "deck": ["STRIKE"] * 10, "potions": []}],
         "enemies": [{"id": "JAW_WORM", "hp": 42, "max_hp": 42}]},
        {"ev": "turn_start", "turn": 1, "actor": "P1", "actor_control": "ai",
         "players": [{"actor": "P1", "hp": 50, "max_hp": 80, "block": 5, "energy": 3, "max_energy": 3, "hand": ["STRIKE"], "draw_n": 5, "disc_n": 0, "powers": []}],
         "enemies": [{"id": "JAW_WORM", "hp": 42, "max_hp": 42, "block": 0, "powers": [], "intent_total_dmg": 11.0}]},
        {"ev": "battle_end", "result": "win", "turns": 1, "final_players": [{"actor": "P1", "hp": 44}]},
    ]
    with open(ev_legacy_battle, "w", encoding="utf-8") as fh:
        for obj in events_old:
            fh.write(json.dumps(obj) + "\n")

    loaded = train_nnue_value.load_battles(tmp)
    samples = train_nnue_value.build_samples(loaded)
    check(len(samples) == 2, "build_samples produces 1 sample per battle (prefers turn_end_state over turn_start)")
    new_s = next((s for s in samples if s["human"]), None)
    check(new_s is not None and abs(new_s["x"][7] - 18.0 / 60.0) < 1e-5
          and abs(new_s["x"][8] - 24.0 / 60.0) < 1e-5
          and abs(new_s["x"][9] - 2.0 / 6.0) < 1e-5
          and abs(new_s["x"][10] - 3.0 / 6.0) < 1e-5
          and abs(new_s["x"][14] - 4.0 / 20.0) < 1e-5
          and abs(new_s["x"][47] - 4.0 / 12.0) < 1e-5
          and abs(new_s["x"][25] - 6.0 / 60.0) < 1e-5
          and abs(new_s["x"][44] - 1.0) < 1e-5
          and abs(new_s["x"][46] - 2.0 / 5.0) < 1e-5
          and abs(new_s["x"][35] - 3.0 / 10.0) < 1e-5,
          "turn_end_state parses Osty/Orb/Stars/Exhaust/CardsPlayed/Incoming/Elite/Potions/Mech cleanly")
    check(train_nnue_value.ALPHA == 12.0, "train_nnue_value.ALPHA == 12.0")

# ---------------------------------------------------------------------------
# 3. C# Runtime Checks: 4000 Retention, HumanArchive, DeckDiet, NNUE Golden
# ---------------------------------------------------------------------------
with tempfile.TemporaryDirectory() as tmp_cs:
    # Export deterministic Python NNUE weights with alpha=12.0 and golden_samples
    net = train_nnue_value.init_net(42)
    z_in = [0.25 * ((i % 5) - 2) for i in range(train_nnue_value.INPUT_DIM)]
    py_out, _, _, _, _ = train_nnue_value.forward(net, z_in)
    flat = train_nnue_value.flatten(net)
    weights_path = os.path.join(tmp_cs, "nnue_test_weights.json")
    payload = {
        "nnue_version": 1,
        "schema": "aiteammate_nnue_value",
        "feature_names": train_nnue_value.FEATURE_NAMES,
        "mean": [0.0] * train_nnue_value.INPUT_DIM,
        "std": [1.0] * train_nnue_value.INPUT_DIM,
        "w1": flat["w1"], "b1": flat["b1"],
        "w2": flat["w2"], "b2": flat["b2"],
        "w3": flat["w3"], "b3": flat["b3"],
        "alpha": 12.0,
        "scale": 1.0,
        "golden_samples": [{"input": z_in, "output": py_out}],
    }
    with open(weights_path, "w", encoding="utf-8") as fh:
        json.dump(payload, fh)

    # Create 205 top-level trace files + 2 HumanArchive files
    ret_dir = os.path.join(tmp_cs, "BattleTraces")
    ret_arch = os.path.join(ret_dir, "HumanArchive")
    os.makedirs(ret_arch, exist_ok=True)
    for i in range(205):
        p = os.path.join(ret_dir, f"battle-20261122-{i:06d}.jsonl")
        with open(p, "w", encoding="utf-8") as fh:
            fh.write("{}\n")
    for i in range(2):
        p = os.path.join(ret_arch, f"battle-20261122-arch{i}.jsonl")
        with open(p, "w", encoding="utf-8") as fh:
            fh.write("{}\n")

    cs_src = os.path.join(tmp_cs, "Test5194.cs")
    cs_exe = os.path.join(tmp_cs, "Test5194.exe")
    with open(cs_src, "w", encoding="utf-8") as fh:
        fh.write(r'''using System;
using System.IO;
using System.Reflection;
using AiTeammate;

public static class Test5194
{
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64",
                @"F:\dev\AiTeammate\mod"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        return Run(args[0], args[1], double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
    }

    static int Run(string retDir, string weightsPath, double pyGolden)
    {
        int fail = 0;
        Action<bool, string> chk = delegate(bool cond, string msg)
        {
            Console.WriteLine((cond ? "[PASS] " : "[FAIL] ") + msg);
            if (!cond) fail++;
        };

        // Retention 4000 keeps all 205 files + HumanArchive
        BattleTraceRecorder.EnforceRetention(retDir, 4000);
        int topAfter4000 = Directory.GetFiles(retDir, "battle-*.jsonl").Length;
        int archAfter4000 = Directory.GetFiles(Path.Combine(retDir, "HumanArchive"), "battle-*.jsonl").Length;
        chk(topAfter4000 == 205 && archAfter4000 == 2, "C# EnforceRetention(4000) keeps 205 top-level and 2 HumanArchive files");

        // Retention 5 trims top-level to 5 but NEVER deletes HumanArchive
        BattleTraceRecorder.EnforceRetention(retDir, 5);
        int topAfter5 = Directory.GetFiles(retDir, "battle-*.jsonl").Length;
        int archAfter5 = Directory.GetFiles(Path.Combine(retDir, "HumanArchive"), "battle-*.jsonl").Length;
        chk(topAfter5 == 5 && archAfter5 == 2, "C# EnforceRetention(5) trims top-level to 5 and preserves HumanArchive");

        // ShouldArchiveHumanBattle guard
        chk(BattleTraceRecorder.ShouldArchiveHumanBattle("{\"actor_control\":\"human_local\"}", false, false), "ShouldArchiveHumanBattle true for human_local non-headless");
        chk(!BattleTraceRecorder.ShouldArchiveHumanBattle("{\"actor_control\":\"human_local\"}", true, true), "ShouldArchiveHumanBattle false when headless");
        chk(!BattleTraceRecorder.ShouldArchiveHumanBattle("{\"actor_control\":\"ai\"}", false, false), "ShouldArchiveHumanBattle false for pure AI");

        // DeckDietPolicy5_192 gentle 14..18 thresholds (38..54)
        chk(Math.Abs(DeckDietPolicy5_192.SkipThreshold(14, 0.0) - 38.0) < 1e-6, "DeckDiet SkipThreshold(14) == 38.0");
        chk(Math.Abs(DeckDietPolicy5_192.SkipThreshold(16, 0.0) - 46.0) < 1e-6, "DeckDiet SkipThreshold(16) == 46.0");
        chk(Math.Abs(DeckDietPolicy5_192.SkipThreshold(18, 0.0) - 54.0) < 1e-6, "DeckDiet SkipThreshold(18) == 54.0");

        // NNUE Load + Golden Cross-Language Check + alpha=12.0
        bool okLoad = CombatNnueEvaluator5_193.LoadFromPath(weightsPath, true);
        float[] z = new float[CombatNnueEvaluator5_193.InputDim];
        for (int i = 0; i < z.Length; i++) z[i] = 0.25f * ((i % 5) - 2);
        double csOut = 0.0;
        bool okFwd = CombatNnueEvaluator5_193.ForwardNormalized(z, out csOut);
        double diff = Math.Abs(csOut - pyGolden);
        chk(okLoad && okFwd && diff < 1e-5, "C# <-> Python NNUE golden forward error < 1e-5 (diff=" + diff.ToString("E2") + ")");

        return fail > 0 ? 1 : 0;
    }
}
''')

    refs = [
        os.path.join(STS2_DIR, "mscorlib.dll"),
        os.path.join(STS2_DIR, "netstandard.dll"),
        os.path.join(STS2_DIR, "System.Private.CoreLib.dll"),
        os.path.join(STS2_DIR, "System.Runtime.dll"),
        os.path.join(STS2_DIR, "System.Collections.dll"),
        os.path.join(STS2_DIR, "System.Console.dll"),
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

    tmp_exe = os.path.join(STS2_DIR, "_tmp_test_5_194.exe")
    tmp_rc = os.path.join(STS2_DIR, "_tmp_test_5_194.runtimeconfig.json")
    try:
        shutil.copy2(cs_exe, tmp_exe)
        shutil.copy2(SRC_RC, tmp_rc)
        run = subprocess.run(["dotnet", tmp_exe, ret_dir, weights_path, repr(py_out)],
                             capture_output=True, text=True, encoding="utf-8", errors="replace")
        print(run.stdout.strip())
        if run.returncode != 0:
            failed += 1
        else:
            passed += 8
    finally:
        for p in (tmp_exe, tmp_rc):
            if os.path.exists(p):
                try:
                    os.remove(p)
                except Exception:
                    pass

print(f"Summary: {passed} passed, {failed} failed")
sys.exit(1 if failed > 0 else 0)
