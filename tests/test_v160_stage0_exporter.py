#!/usr/bin/env python3
"""
v1.6.0 Stage 0 PR-2 offline verification suite:
1. Env gate off -> IsEnabled == false, no directory/file created.
2. 1P (party_size == 1) -> never samples.
3. 4P duplicate triggers in same round -> deduplicated cleanly.
4. Clean win / lose backfill formula assertions (remaining_turns, team_hp_loss_remaining,
   team_net_hp_delta including healing, self_hp_loss_remaining, allies_died_after, min_ally_hp_ratio_end).
5. abandoned / stall -> entire battle discarded, zero lines written.
6. verify_v16_sample_isolation.py PASS on valid training seed, FAIL on Lockbox60 & Clean60 seeds.
7. DLL SHA-256 consistency across mod/, scratch/bin/, and game mods/.
"""

from __future__ import annotations

import hashlib
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
SCRATCH_DLL = REPO / "scratch" / "bin" / "AiTeammate.dll"
GAME_DLL = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core\AiTeammate.dll")
VERIFIER = REPO / "scripts" / "verify_v16_sample_isolation.py"
CSC = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
DOTNET = shutil.which("dotnet") or r"C:\Program Files\dotnet\dotnet.exe"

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


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while True:
            chunk = f.read(1 << 20)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


CS_RUNNER = r"""
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

class TestV160Stage0ExporterRunner
{
    public static int Main(string[] args)
    {
        string tempDir = args.Length > 0 ? args[0] : AppDomain.CurrentDomain.BaseDirectory;
        string sts2Dir = args.Length > 1 ? args[1] : null;
        string outDir = args.Length > 2 ? args[2] : Path.Combine(tempDir, "samples");
        if (!string.IsNullOrEmpty(sts2Dir))
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                string simpleName = new AssemblyName(e.Name).Name;
                string cand1 = Path.Combine(tempDir, simpleName + ".dll");
                if (File.Exists(cand1)) return Assembly.LoadFrom(cand1);
                string cand2 = Path.Combine(sts2Dir, simpleName + ".dll");
                if (File.Exists(cand2)) return Assembly.LoadFrom(cand2);
                return null;
            };
        }
        Type t = typeof(TestV160Stage0ExporterRunner).Assembly.GetType("RunnerBody");
        MethodInfo m = t.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        return (int)m.Invoke(null, new object[] { outDir });
    }
}

class RunnerBody
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    static T Uninit<T>() { return (T)FormatterServices.GetUninitializedObject(typeof(T)); }

    static void SetMember(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo fi = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fi != null) { fi.SetValue(obj, val); return; }
            PropertyInfo pi = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (pi != null && pi.CanWrite) { pi.SetValue(obj, val, null); return; }
            FieldInfo bf = t.GetField("<" + name + ">k__BackingField", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (bf != null) { bf.SetValue(obj, val); return; }
            t = t.BaseType;
        }
    }

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side, CombatState cs)
    {
        Creature c = Uninit<Creature>();
        SetMember(c, "_currentHp", hp);
        SetMember(c, "_maxHp", maxHp);
        SetMember(c, "_block", block);
        SetMember(c, "CurrentHp", hp);
        SetMember(c, "MaxHp", maxHp);
        SetMember(c, "Block", block);
        SetMember(c, "Side", side);
        SetMember(c, "_side", side);
        SetMember(c, "CombatState", cs);
        SetMember(c, "_combatState", cs);
        SetMember(c, "_powers", new List<PowerModel>());
        return c;
    }

    static Player MakePlayer(ulong netId, int hp, int maxHp, int block, int energy, int round, CombatState cs)
    {
        Player p = Uninit<Player>();
        Creature c = MakeCreature(hp, maxHp, block, CombatSide.Player, cs);
        PlayerCombatState pcs = Uninit<PlayerCombatState>();
        SetMember(pcs, "_energy", energy);
        SetMember(pcs, "Energy", energy);
        SetMember(pcs, "_turnNumber", round);
        SetMember(pcs, "TurnNumber", round);
        SetMember(p, "NetId", netId);
        SetMember(p, "_netId", netId);
        SetMember(p, "Creature", c);
        SetMember(p, "_creature", c);
        SetMember(c, "<Player>k__BackingField", p);
        SetMember(c, "_player", p);
        SetMember(p, "PlayerCombatState", pcs);
        SetMember(p, "_playerCombatState", pcs);
        SetMember(p, "_relics", new List<RelicModel>());
        SetMember(p, "_potionSlots", new List<PotionModel>());
        return p;
    }

    static CombatState BindCombat(CombatState cs, List<Player> players, List<Creature> enemies)
    {
        List<Creature> allies = new List<Creature>();
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i] != null && players[i].Creature != null)
            {
                allies.Add(players[i].Creature);
                SetMember(players[i].Creature, "CombatState", cs);
                SetMember(players[i].Creature, "_combatState", cs);
            }
        }
        SetMember(cs, "_allies", allies);
        SetMember(cs, "Allies", allies);
        SetMember(cs, "_players", players);
        SetMember(cs, "Players", players);
        SetMember(cs, "_enemies", enemies);
        SetMember(cs, "Enemies", enemies);
        return cs;
    }

    static CombatState MakeCombat(int round, List<Player> players, List<Creature> enemies)
    {
        CombatState cs = Uninit<CombatState>();
        SetMember(cs, "RoundNumber", round);
        SetMember(cs, "_roundNumber", round);
        return BindCombat(cs, players, enemies);
    }

    static void ResetExporterEnv(string enableVal, string dirVal, string splitVal, string seedVal)
    {
        Environment.SetEnvironmentVariable("AITEAMMATE_EXPORT_4P_SAMPLES", enableVal);
        Environment.SetEnvironmentVariable("AITEAMMATE_EXPORT_4P_SAMPLES_DIR", dirVal);
        Environment.SetEnvironmentVariable("AITEAMMATE_EXPORT_4P_SPLIT", splitVal);
        Environment.SetEnvironmentVariable("AITEAMMATE_HEADLESS_SEED", seedVal);
        MethodInfo reset = typeof(CoopValueSampleExporter6_0).GetMethod("ResetEnvCacheForTests", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (reset != null) reset.Invoke(null, null);
    }

    static int GetPendingCount()
    {
        PropertyInfo p = typeof(CoopValueSampleExporter6_0).GetProperty("PendingCountForTests", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        return p != null ? (int)p.GetValue(null, null) : -1;
    }

    public static int RunTests(string outDir)
    {
        // Test 1: disabled by default -> no directory or file created
        string disabledDir = Path.Combine(outDir, "disabled");
        ResetExporterEnv(null, disabledDir, "unit", "10001");
        Check(!CoopValueSampleExporter6_0.IsEnabled, "disabled when env unset");
        List<Player> p4 = new List<Player>();
        List<Creature> enemies = new List<Creature>();
        CombatState cs4 = MakeCombat(1, p4, enemies);
        for (int i = 0; i < 4; i++) p4.Add(MakePlayer((ulong)(i + 1), 60, 80, 0, 3, 1, cs4));
        enemies.Add(MakeCreature(50, 50, 0, CombatSide.Enemy, cs4));
        cs4 = BindCombat(cs4, p4, enemies);
        CoopValueSampleExporter6_0.OnBattleStart("b_off", cs4);
        CoopValueSampleExporter6_0.OnActorTurnEnd(cs4, p4[0], 1);
        CoopValueSampleExporter6_0.OnBattleEnd("b_off", "win", cs4);
        Check(!Directory.Exists(disabledDir), "disabled exporter creates no directory/file");

        // Test 2: enabled with "true" (case-insensitive) + 1P never samples
        string onePDir = Path.Combine(outDir, "onep");
        ResetExporterEnv("TrUe", onePDir, "unit", "10001");
        Check(CoopValueSampleExporter6_0.IsEnabled, "enabled when env=TrUe (case-insensitive)");
        List<Player> p1List = new List<Player>();
        CombatState cs1 = MakeCombat(1, p1List, enemies);
        p1List.Add(MakePlayer(1UL, 70, 80, 0, 3, 1, cs1));
        cs1 = BindCombat(cs1, p1List, enemies);
        CoopValueSampleExporter6_0.OnBattleStart("b_1p", cs1);
        CoopValueSampleExporter6_0.OnActorTurnEnd(cs1, p1List[0], 1);
        Check(GetPendingCount() == 0, "1P battle produces 0 pending samples");
        CoopValueSampleExporter6_0.OnBattleEnd("b_1p", "win", cs1);
        Check(!Directory.Exists(onePDir), "1P battle writes no file");

        // Test 3: 4P dedup + win backfill (including healing net delta check)
        string winDir = Path.Combine(outDir, "win");
        ResetExporterEnv("1", winDir, "unit", "10001");
        List<Player> pw = new List<Player>();
        List<Creature> ew = new List<Creature>();
        CombatState csw = MakeCombat(2, pw, ew);
        pw.Add(MakePlayer(1UL, 50, 80, 5, 1, 2, csw));
        pw.Add(MakePlayer(2UL, 40, 80, 0, 0, 2, csw));
        pw.Add(MakePlayer(3UL, 30, 80, 0, 2, 2, csw));
        pw.Add(MakePlayer(4UL, 20, 80, 0, 1, 2, csw)); // sum=140, alive=4
        ew.Add(MakeCreature(40, 40, 0, CombatSide.Enemy, csw));
        csw = BindCombat(csw, pw, ew);
        CoopValueSampleExporter6_0.OnBattleStart("b_win", csw);
        CoopValueSampleExporter6_0.OnActorTurnEnd(csw, pw[0], 2);
        CoopValueSampleExporter6_0.OnActorTurnEnd(csw, pw[0], 2); // duplicate!
        CoopValueSampleExporter6_0.OnActorTurnEnd(csw, pw[1], 2);
        Check(GetPendingCount() == 2, "4P dedup keeps 2 actor samples (duplicate dropped)");
        // Advance to round 5: P1 healed to 60 (+10), P2 dropped to 35, P3 dropped to 30, P4 died (0). End sum=125, alive=3
        SetMember(csw, "RoundNumber", 5);
        SetMember(csw, "_roundNumber", 5);
        SetMember(pw[0].Creature, "_currentHp", 60);
        SetMember(pw[1].Creature, "_currentHp", 35);
        SetMember(pw[2].Creature, "_currentHp", 30);
        SetMember(pw[3].Creature, "_currentHp", 0);
        CoopValueSampleExporter6_0.OnBattleEnd("b_win", "win", csw);
        Check(GetPendingCount() == 0, "buffer cleared after clean win flush");

        // Test 4: healing battle (team_net_hp_delta > 0, team_hp_loss_remaining == 0)
        string healDir = Path.Combine(outDir, "heal");
        ResetExporterEnv("1", healDir, "heal", "10002");
        List<Player> ph = new List<Player>();
        List<Creature> eh = new List<Creature>();
        CombatState csh = MakeCombat(1, ph, eh);
        ph.Add(MakePlayer(1UL, 40, 80, 0, 1, 1, csh));
        ph.Add(MakePlayer(2UL, 40, 80, 0, 1, 1, csh)); // sum=80
        eh.Add(MakeCreature(10, 10, 0, CombatSide.Enemy, csh));
        csh = BindCombat(csh, ph, eh);
        CoopValueSampleExporter6_0.OnBattleStart("b_heal", csh);
        CoopValueSampleExporter6_0.OnActorTurnEnd(csh, ph[0], 1);
        SetMember(csh, "RoundNumber", 2);
        SetMember(csh, "_roundNumber", 2);
        SetMember(ph[0].Creature, "_currentHp", 52);
        SetMember(ph[1].Creature, "_currentHp", 45); // sum=97 -> net delta = +17, loss_rem = 0
        CoopValueSampleExporter6_0.OnBattleEnd("b_heal", "win", csh);

        // Test 5: lose battle
        string loseDir = Path.Combine(outDir, "lose");
        ResetExporterEnv("1", loseDir, "lose", "10003");
        List<Player> pl = new List<Player>();
        List<Creature> el = new List<Creature>();
        CombatState csl = MakeCombat(3, pl, el);
        pl.Add(MakePlayer(1UL, 20, 80, 0, 0, 3, csl));
        pl.Add(MakePlayer(2UL, 15, 80, 0, 0, 3, csl)); // sum=35, alive=2
        el.Add(MakeCreature(100, 100, 0, CombatSide.Enemy, csl));
        csl = BindCombat(csl, pl, el);
        CoopValueSampleExporter6_0.OnBattleStart("b_lose", csl);
        CoopValueSampleExporter6_0.OnActorTurnEnd(csl, pl[0], 3);
        SetMember(csl, "RoundNumber", 4);
        SetMember(csl, "_roundNumber", 4);
        SetMember(pl[0].Creature, "_currentHp", 0);
        SetMember(pl[1].Creature, "_currentHp", 0);
        CoopValueSampleExporter6_0.OnBattleEnd("b_lose", "lose", csl);

        // Test 6: abandoned / stall discarded without writing to disk
        string dirtyDir = Path.Combine(outDir, "dirty");
        ResetExporterEnv("1", dirtyDir, "dirty", "10001");
        CoopValueSampleExporter6_0.OnBattleStart("b_ab", csw);
        SetMember(pw[0].Creature, "_currentHp", 50);
        SetMember(pw[3].Creature, "_currentHp", 20);
        CoopValueSampleExporter6_0.OnActorTurnEnd(csw, pw[0], 2);
        Check(GetPendingCount() == 1, "pending sample buffered before abandoned");
        CoopValueSampleExporter6_0.OnBattleEnd("b_ab", "abandoned", csw);
        Check(GetPendingCount() == 0, "abandoned clears pending buffer");
        CoopValueSampleExporter6_0.OnBattleStart("b_st", csw);
        CoopValueSampleExporter6_0.OnActorTurnEnd(csw, pw[1], 2);
        CoopValueSampleExporter6_0.OnBattleEnd("b_st", "stall", csw);
        Check(GetPendingCount() == 0, "stall clears pending buffer");
        Check(!Directory.Exists(dirtyDir), "abandoned/stall write zero files");

        Console.WriteLine("C#_SUMMARY: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def read_jsonl_records(d: Path) -> list[dict]:
    files = sorted(d.glob("*.jsonl"))
    recs: list[dict] = []
    for f in files:
        for ln in f.read_text(encoding="utf-8").splitlines():
            ln = ln.strip()
            if ln:
                recs.append(json.loads(ln))
    return recs


def main() -> int:
    # 1. DLL hash consistency check
    h_repo = sha256_file(REPO_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    h_game = sha256_file(GAME_DLL)
    check(h_repo == h_scratch == h_game,
          f"DLL SHA-256 identical across 3 locations ({h_repo[:16]}...)")

    with tempfile.TemporaryDirectory(prefix="test_v160_s0_exp_") as tmp_str:
        tmp_dir = Path(tmp_str)
        samples_root = tmp_dir / "samples"
        temp_mod_dll = tmp_dir / "AiTeammate.dll"
        shutil.copy2(REPO_DLL, temp_mod_dll)

        cs_path = tmp_dir / "TestV160Stage0ExporterRunner.cs"
        exe_path = tmp_dir / "TestV160Stage0ExporterRunner.exe"
        rc_path = tmp_dir / "TestV160Stage0ExporterRunner.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Runtime.Extensions.dll", "System.Runtime.Serialization.Formatters.dll",
            "System.Runtime.Serialization.Primitives.dll", "System.Collections.dll",
            "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
            "System.IO.dll", "System.IO.FileSystem.dll", "System.Threading.dll",
            "System.Diagnostics.Process.dll", "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
        ]
        cmd = [
            CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_path}", f"/r:{temp_mod_dll}",
        ]
        for r in refs:
            rp = STS2_DIR / r
            if rp.exists():
                cmd.append(f"/r:{rp}")
        cmd.append(str(cs_path))

        cres = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        check(cres.returncode == 0, "C# TestV160Stage0ExporterRunner compiled cleanly")
        if cres.returncode != 0:
            print(cres.stdout)
            print(cres.stderr)
            return 1

        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [str(STS2_DIR)],
            }
        }), encoding="utf-8")

        rres = subprocess.run(
            [DOTNET, "exec", str(exe_path), str(tmp_dir), str(STS2_DIR), str(samples_root)],
            cwd=str(tmp_dir), capture_output=True, text=True, encoding="utf-8", errors="replace",
        )
        print(rres.stdout.rstrip())
        if rres.stderr.strip():
            print(rres.stderr.rstrip())
        check(rres.returncode == 0, "C# exporter runtime assertions passed")

        # 2. Verify win backfill values exactly
        win_recs = read_jsonl_records(samples_root / "win")
        check(len(win_recs) == 2, f"win battle wrote exactly 2 deduplicated samples (got {len(win_recs)})")
        if len(win_recs) == 2:
            s0, s1 = win_recs[0], win_recs[1]
            check(s0["schema_ver"] == 1 and len(s0["nnue56"]) == 56 and len(s0["allies"]) == 4,
                  "win sample schema_ver=1, nnue56=56, allies=4")
            check(s0["fight_won"] == 1 and s0["remaining_turns"] == 3,
                  f"win s0 fight_won=1, remaining_turns=3 (got {s0['fight_won']}, {s0['remaining_turns']})")
            check(s0["team_hp_loss_remaining"] == 15 and s0["team_net_hp_delta"] == -15,
                  f"win s0 team_hp_loss_remaining=15, team_net_hp_delta=-15 (got {s0['team_hp_loss_remaining']}, {s0['team_net_hp_delta']})")
            check(s0["self_hp_loss_remaining"] == 0 and s0["allies_died_after"] == 1 and s0["min_ally_hp_ratio_end"] == 0.0,
                  f"win s0 self_hp_loss=0 (healed), allies_died_after=1, min_ratio=0.0 (got {s0['self_hp_loss_remaining']}, {s0['allies_died_after']}, {s0['min_ally_hp_ratio_end']})")
            check(s1["self_hp_loss_remaining"] == 5 and s1["allies_died_after"] == 1,
                  f"win s1 self_hp_loss=5, allies_died_after=1 (got {s1['self_hp_loss_remaining']}, {s1['allies_died_after']})")

        # 3. Verify healing net delta preserved
        heal_recs = read_jsonl_records(samples_root / "heal")
        check(len(heal_recs) == 1, f"heal battle wrote 1 sample (got {len(heal_recs)})")
        if len(heal_recs) == 1:
            sh = heal_recs[0]
            check(sh["team_hp_loss_remaining"] == 0 and sh["team_net_hp_delta"] == 17,
                  f"heal preserves team_net_hp_delta=+17 with loss_rem=0 (got {sh['team_hp_loss_remaining']}, {sh['team_net_hp_delta']})")

        # 4. Verify lose backfill values exactly
        lose_recs = read_jsonl_records(samples_root / "lose")
        check(len(lose_recs) == 1, f"lose battle wrote 1 sample (got {len(lose_recs)})")
        if len(lose_recs) == 1:
            sl = lose_recs[0]
            check(sl["fight_won"] == 0 and sl["remaining_turns"] == 1
                  and sl["team_hp_loss_remaining"] == 35 and sl["team_net_hp_delta"] == -35
                  and sl["self_hp_loss_remaining"] == 20 and sl["allies_died_after"] == 2,
                  f"lose backfill exact match ({sl})")

        # 5. Verifier positive test (valid training seeds)
        v_ok = subprocess.run(
            [sys.executable, str(VERIFIER), "--dir", str(samples_root / "win")],
            capture_output=True, text=True, encoding="utf-8", errors="replace",
        )
        check(v_ok.returncode == 0, "verify_v16_sample_isolation.py PASS on valid training seed 10001")

        # 6. Verifier negative tests (injected Lockbox60 and Clean60 seeds)
        sys.path.insert(0, str(REPO / "scripts"))
        import verify_v16_sample_isolation as vmod
        lb60 = vmod.load_lockbox60_seeds()
        for label, bad_seed in (("Lockbox60", lb60[0]), ("Clean60", 30001)):
            bad_dir = tmp_dir / f"bad_{label}"
            bad_dir.mkdir(parents=True, exist_ok=True)
            bad_rec = dict(win_recs[0])
            bad_rec["seed"] = str(bad_seed)
            (bad_dir / "samples_bad_pid1.jsonl").write_text(json.dumps(bad_rec) + "\n", encoding="utf-8")
            v_bad = subprocess.run(
                [sys.executable, str(VERIFIER), "--dir", str(bad_dir)],
                capture_output=True, text=True, encoding="utf-8", errors="replace",
            )
            check(v_bad.returncode != 0 and str(bad_seed) in (v_bad.stderr + v_bad.stdout),
                  f"verify_v16_sample_isolation.py FAIL on injected {label} seed {bad_seed}")

    print(f"SUMMARY: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
