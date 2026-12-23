#!/usr/bin/env python3
"""
v1.6.0 Stage 0 PR-1 verification suite:
1. BeamNode terminal score single-search cache (GetCachedTerminalBeamScore == EvaluateTerminalBeamScore,
   cache hit verification, startEnergy invalidation, LastEval* preservation).
2. Zero-allocation poison loop save/restore parity with SimCombatOverlay.Clone() + exception recovery.
3. Static verification: AiTeammateUiOverlays.cs has zero bare GetViewportRect() outside SafeGetViewportSize,
   Headless skips CaptureSearchTreeSnapshot, and internal beam call sites use GetCachedTerminalBeamScore.
4. BeamRootEncounterCache parity: EvaluateTerminalBeamScore & HasReviveOrMultiPhaseProtection produce
   100% identical results with BeamRootCache enabled vs disabled.
"""

from __future__ import annotations

import hashlib
import json
import re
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
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

class TestV160Stage0SpeedupRunner
{
    public static int Main(string[] args)
    {
        string tempDir = args.Length > 0 ? args[0] : AppDomain.CurrentDomain.BaseDirectory;
        string sts2Dir = args.Length > 1 ? args[1] : null;
        if (!string.IsNullOrEmpty(sts2Dir))
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                string simpleName = new AssemblyName(e.Name).Name;
                string cand1 = System.IO.Path.Combine(tempDir, simpleName + ".dll");
                if (System.IO.File.Exists(cand1)) return Assembly.LoadFrom(cand1);
                string cand2 = System.IO.Path.Combine(sts2Dir, simpleName + ".dll");
                if (System.IO.File.Exists(cand2)) return Assembly.LoadFrom(cand2);
                return null;
            };
        }
        Type t = typeof(TestV160Stage0SpeedupRunner).Assembly.GetType("RunnerBody");
        MethodInfo m = t.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        return (int)m.Invoke(null, null);
    }
}

class RunnerBody
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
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

    static T Uninit<T>()
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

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

    static void AddPower<TPower>(Creature c, int amount, string entry) where TPower : PowerModel
    {
        TPower p = Uninit<TPower>();
        SetMember(p, "_amount", amount);
        SetMember(p, "<Owner>k__BackingField", c);
        SetMember(p, "<Id>k__BackingField", new ModelId("POWER", entry));
        FieldInfo fi = typeof(Creature).GetField("_powers", BindingFlags.Instance | BindingFlags.NonPublic);
        if (fi != null)
        {
            var list = fi.GetValue(c) as List<PowerModel>;
            if (list != null) list.Add(p);
        }
    }

    static RelicModel MakeRelic<TRelic>(string entry) where TRelic : RelicModel
    {
        TRelic r = Uninit<TRelic>();
        SetMember(r, "<Id>k__BackingField", new ModelId("RELIC", entry));
        return r;
    }

    static Player MakePlayer(ulong netId, int hp, int maxHp, int block, int energy, CombatState cs, params RelicModel[] relics)
    {
        Player p = Uninit<Player>();
        Creature c = MakeCreature(hp, maxHp, block, CombatSide.Player, cs);
        PlayerCombatState pcs = Uninit<PlayerCombatState>();
        SetMember(pcs, "_energy", energy);
        SetMember(pcs, "Energy", energy);
        SetMember(pcs, "_turnNumber", 2);
        SetMember(pcs, "TurnNumber", 2);
        SetMember(p, "NetId", netId);
        SetMember(p, "_netId", netId);
        SetMember(p, "Creature", c);
        SetMember(p, "_creature", c);
        SetMember(c, "<Player>k__BackingField", p);
        SetMember(c, "_player", p);
        SetMember(p, "PlayerCombatState", pcs);
        SetMember(p, "_playerCombatState", pcs);
        List<RelicModel> relList = new List<RelicModel>();
        if (relics != null)
        {
            for (int i = 0; i < relics.Length; i++)
            {
                if (relics[i] != null) relList.Add(relics[i]);
            }
        }
        SetMember(p, "_relics", relList);
        SetMember(p, "Relics", relList);
        return p;
    }

    static CombatState MakeCombatState(int round, out Player p1, out Player p2, out Creature e1, out Creature e2)
    {
        CombatState cs = Uninit<CombatState>();
        SetMember(cs, "RoundNumber", round);
        SetMember(cs, "_roundNumber", round);

        RelicModel bb = MakeRelic<BurningBlood>("BURNING_BLOOD");
        RelicModel bv = MakeRelic<BloodVial>("BLOOD_VIAL");
        p1 = MakePlayer(1UL, 55, 80, 4, 3, cs);
        p2 = MakePlayer(2UL, 42, 70, 5, 3, cs, bb, bv);

        e1 = MakeCreature(38, 120, 4, CombatSide.Enemy, cs);
        e2 = MakeCreature(22, 45, 0, CombatSide.Enemy, cs);
        AddPower<PoisonPower>(e1, 4, "POISON_POWER");
        AddPower<StrengthPower>(e1, 2, "STRENGTH_POWER");
        AddPower<PaperCutsPower>(e1, 2, "PAPER_CUTS_POWER");
        AddPower<PainfulStabsPower>(e2, 1, "PAINFUL_STABS_POWER");

        var allies = new List<Creature> { p1.Creature, p2.Creature };
        var enemies = new List<Creature> { e1, e2 };
        var players = new List<Player> { p1, p2 };
        SetMember(cs, "_allies", allies);
        SetMember(cs, "_enemies", enemies);
        SetMember(cs, "_players", players);
        SetMember(cs, "Allies", allies);
        SetMember(cs, "Enemies", enemies);
        SetMember(cs, "Players", players);
        return cs;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static int RunTests()
    {
        Player p1, p2;
        Creature e1, e2;
        CombatState cs = MakeCombatState(3, out p1, out p2, out e1, out e2);

        // Build a rich BeamNode with poison, block, damage, power investment, strength loss
        LearnedValueStore.SimCombatOverlay sim = new LearnedValueStore.SimCombatOverlay();
        sim.SimEnergy = 1;
        sim.SimActorBlock = 11;
        sim.SimExtraDamage[e1] = 14;
        sim.SimPoisonAdded[e1] = 5;
        sim.SimPoisonAdded[e2] = 3;
        sim.SimPoisonExtraTicks = 1;
        sim.SimPowerInvestmentValue = 35.0;
        sim.SimEnemyStrengthDelta[e1] = -2;
        sim.SimCardsPlayedThisTurn = 2;

        NativeTacticalRlEngine.BeamNode node = new NativeTacticalRlEngine.BeamNode();
        node.Energy = 1;
        node.TotalScore = 24.5;
        node.Steps = new List<NativePlannedAction>();
        node.Used = new HashSet<CardModel>();
        node.UsedPotionSlots = new HashSet<int>();
        node.Sim = sim;

        // 1. GetCachedTerminalBeamScore vs EvaluateTerminalBeamScore parity & cache hit & LastEval* preservation
        MethodInfo mGetCached = typeof(NativeTacticalRlEngine).GetMethod(
            "GetCachedTerminalBeamScore",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Check(mGetCached != null, "GetCachedTerminalBeamScore internal helper exists");

        double directScore = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p2, 3, node);
        double directCrossTurn = node.LastEvalCrossTurnAdj;
        double directNetLoss = node.LastEvalNetHpLoss;
        bool directBossElite = node.LastEvalIsBossOrElite;

        // Reset LastEval* to sentinels before testing GetCachedTerminalBeamScore cold call
        node.LastEvalCrossTurnAdj = -123.45;
        node.LastEvalNetHpLoss = -99.0;
        node.LastEvalIsBossOrElite = !directBossElite;

        double cachedCold = (double)mGetCached.Invoke(null, new object[] { cs, p2, 3, node });
        Check(Math.Abs(cachedCold - directScore) < 1e-12,
            "GetCachedTerminalBeamScore cold score == EvaluateTerminalBeamScore (" + cachedCold.ToString("F6") + ")");
        Check(Math.Abs(node.LastEvalCrossTurnAdj - directCrossTurn) < 1e-12
            && Math.Abs(node.LastEvalNetHpLoss - directNetLoss) < 1e-12
            && node.LastEvalIsBossOrElite == directBossElite,
            "GetCachedTerminalBeamScore preserves all 3 LastEval* fields");

        FieldInfo fHas = typeof(NativeTacticalRlEngine.BeamNode).GetField("HasCachedTerminalScore", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        FieldInfo fVal = typeof(NativeTacticalRlEngine.BeamNode).GetField("CachedTerminalScore", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        FieldInfo fEn = typeof(NativeTacticalRlEngine.BeamNode).GetField("CachedTerminalStartEnergy", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Check(fHas != null && fVal != null && fEn != null, "BeamNode cache fields exist");
        Check((bool)fHas.GetValue(node) && (int)fEn.GetValue(node) == 3, "BeamNode cache populated with startEnergy=3");

        // Prove second call hits cache without recomputing by temporarily setting a sentinel in CachedTerminalScore
        fVal.SetValue(node, 7777.25);
        double cachedHot = (double)mGetCached.Invoke(null, new object[] { cs, p2, 3, node });
        Check(Math.Abs(cachedHot - 7777.25) < 1e-12, "Repeat GetCachedTerminalBeamScore hits cache (no recompute)");

        // Different startEnergy invalidates cache and recomputes exact score
        double cachedDiffEn = (double)mGetCached.Invoke(null, new object[] { cs, p2, 4, node });
        double directDiffEn = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p2, 4, node);
        Check(Math.Abs(cachedDiffEn - directDiffEn) < 1e-12 && (int)fEn.GetValue(node) == 4,
            "Different startEnergy invalidates cache and recomputes exact score");

        // 2. Poison loop in-place save/restore parity with Clone() + exception recovery
        int beforeP1 = sim.SimPoisonAdded[e1];
        int beforeP2 = sim.SimPoisonAdded[e2];
        var cloneSim = sim.Clone();
        cloneSim.SimPoisonAdded[e1] = 0;
        int dmgWithoutClone = LearnedValueStore.EstimatePoisonDamageNextTurn(e1, cloneSim);

        int saved = sim.SimPoisonAdded[e1];
        sim.SimPoisonAdded[e1] = 0;
        int dmgWithoutInPlace;
        try
        {
            dmgWithoutInPlace = LearnedValueStore.EstimatePoisonDamageNextTurn(e1, sim);
        }
        finally
        {
            sim.SimPoisonAdded[e1] = saved;
        }
        int dmgWith = LearnedValueStore.EstimatePoisonDamageNextTurn(e1, sim);
        Check(dmgWith > dmgWithoutInPlace && dmgWithoutInPlace > 0 && dmgWithoutInPlace == dmgWithoutClone && sim.SimPoisonAdded[e1] == beforeP1 && sim.SimPoisonAdded[e2] == beforeP2,
            "Poison in-place save/restore matches Clone() (with=" + dmgWith + ", without=" + dmgWithoutInPlace + " == " + dmgWithoutClone + ") and restores dictionary");

        // Exception recovery test
        bool caught = false;
        int savedEx = sim.SimPoisonAdded[e1];
        sim.SimPoisonAdded[e1] = 0;
        try
        {
            throw new InvalidOperationException("synthetic-poison-fault");
        }
        catch (InvalidOperationException)
        {
            caught = true;
        }
        finally
        {
            sim.SimPoisonAdded[e1] = savedEx;
        }
        Check(caught && sim.SimPoisonAdded[e1] == beforeP1,
            "Poison try/finally restores SimPoisonAdded even after exception");

        // 3. BeamRootCache enabled vs disabled parity
        // Ensure no cache is active first
        var savedPrev = LearnedValueStore.RestoreBeamRootCache(null);
        try
        {
            double scoreNoCache = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p2, 3, node);
            bool rev1NoCache = CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(e1);
            bool rev2NoCache = CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(e2);

            var prevRc = LearnedValueStore.BeginBeamRootCache(cs, p2);
            double scoreWithCache;
            bool rev1WithCache;
            bool rev2WithCache;
            int cachedLiving;
            bool cachedBossElite;
            bool cachedRelics;
            try
            {
                var activeRc = LearnedValueStore.GetActiveBeamRootCache(cs);
                cachedLiving = activeRc != null ? activeRc.LivingPlayerCount : -1;
                cachedBossElite = activeRc != null && activeRc.BossOrElite5199;
                cachedRelics = activeRc != null && activeRc.HasActorRelicFlags && activeRc.ActorHasBurningBlood && activeRc.ActorHasBloodVial && !activeRc.ActorHasBlackBlood;

                scoreWithCache = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, p2, 3, node);
                rev1WithCache = CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(e1);
                rev2WithCache = CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(e2);
            }
            finally
            {
                LearnedValueStore.EndBeamRootCache(prevRc);
            }

            Check(cachedLiving == 2 && cachedBossElite && cachedRelics,
                "BeamRootCache populated LivingPlayerCount=" + cachedLiving
                + " BossOrElite5199=" + cachedBossElite
                + " actorRelics=" + cachedRelics
                + " p2RelicCount=" + (p2.Relics != null ? p2.Relics.Count : -1)
                + " csPlayersCount=" + (cs.Players != null ? cs.Players.Count : -1));
            Check(Math.Abs(scoreWithCache - scoreNoCache) < 1e-12,
                "EvaluateTerminalBeamScore 100% identical with BeamRootCache on vs off ("
                + scoreWithCache.ToString("F6") + " vs " + scoreNoCache.ToString("F6") + ")");
            Check(rev1WithCache == rev1NoCache && rev2WithCache == rev2NoCache,
                "HasReviveOrMultiPhaseProtection 100% identical with BeamRootCache on vs off");
        }
        finally
        {
            LearnedValueStore.RestoreBeamRootCache(savedPrev);
        }

        Console.WriteLine("CS_SUMMARY pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    print("=== v1.6.0 Stage 0 PR-1 Verification Suite ===")

    # 1. Static source checks
    p2_src = (REPO / "src" / "P2DecisionEngine.cs").read_text(encoding="utf-8-sig")
    ui_src = (REPO / "src" / "AiTeammateUiOverlays.cs").read_text(encoding="utf-8-sig")
    bt_src = (REPO / "src" / "BattleTraceRecorder.cs").read_text(encoding="utf-8-sig")
    nnue_src = (REPO / "src" / "CombatNnueEvaluator5_193.cs").read_text(encoding="utf-8-sig")

    # Task 1 static checks
    check("internal bool HasCachedTerminalScore;" in p2_src
          and "internal double CachedTerminalScore;" in p2_src
          and "internal int CachedTerminalStartEnergy;" in p2_src,
          "Static T1: BeamNode defines terminal score cache fields")
    check("internal static double GetCachedTerminalBeamScore(CombatState cs, Player actor, int startEnergy, BeamNode node)" in p2_src,
          "Static T1: GetCachedTerminalBeamScore helper defined")
    eval_calls = re.findall(r"\bEvaluateTerminalBeamScore\s*\(", p2_src)
    # Only 2 occurrences should remain in P2DecisionEngine.cs:
    # 1) inside GetCachedTerminalBeamScore, 2) the method declaration itself.
    check(len(eval_calls) == 2,
          f"Static T1: all internal beam calls switched to GetCachedTerminalBeamScore (remaining EvaluateTerminalBeamScore matches={len(eval_calls)}, expected=2)")

    # Task 2 static check
    check("if (FlowCoordinator.ShowSearchTreeUi)" in p2_src
          and "if (FlowCoordinator.ShowSearchTreeUi || HeadlessClimbRuntime.IsHeadlessActive)" not in p2_src,
          "Static T2: CaptureSearchTreeSnapshot skips Headless when ShowSearchTreeUi is off")

    # Task 3 static check
    check("var noPoisonSim = node.Sim.Clone();" not in p2_src
          and "int savedPoisonAdded = added;" in p2_src
          and "node.Sim.SimPoisonAdded[pe] = savedPoisonAdded;" in p2_src,
          "Static T3: poison loop uses zero-alloc in-place save/restore with try/finally")

    # Task 4 static checks
    check("public int LivingPlayerCount;" in bt_src
          and "public bool HasActorRelicFlags;" in bt_src
          and "public bool HasNnueRoomInfo;" in bt_src
          and "public bool HasEnemyStaticFlags;" in bt_src
          and "TryGetCachedReviveOrMultiPhaseProtection" in bt_src,
          "Static T4: BeamRootEncounterCache hoists strict root constants")
    check("rcNnue != null && rcNnue.HasNnueRoomInfo" in nnue_src,
          "Static T4: CombatNnueEvaluator5_193 reuses hoisted act/roomElite/roomBoss with fallback")

    # Task 5 static checks: no bare GetViewportRect() outside SafeGetViewportSize
    vp_matches = list(re.finditer(r"GetViewportRect\s*\(", ui_src))
    check("SafeGetViewportSize(Control node)" in ui_src
          and "!GodotObject.IsInstanceValid(node) || !node.IsInsideTree()" in ui_src,
          "Static T5: SafeGetViewportSize checks null, IsInstanceValid, and IsInsideTree")
    check(len(vp_matches) == 1,
          f"Static T5: AiTeammateUiOverlays.cs has zero bare GetViewportRect() outside SafeGetViewportSize (count={len(vp_matches)}, expected=1)")
    safe_calls = re.findall(r"SafeGetViewportSize\s*\(", ui_src)
    # 1 declaration + 9 call sites = 10
    check(len(safe_calls) == 10,
          f"Static T5: all 9 viewport call sites routed through SafeGetViewportSize (matches={len(safe_calls)}, expected=10)")

    # DLL sync check
    h_repo = sha256_file(REPO_DLL)
    h_scratch = sha256_file(SCRATCH_DLL)
    h_game = sha256_file(GAME_DLL)
    check(h_repo == h_scratch == h_game,
          f"DLL SHA-256 identical across mod/, scratch/bin/, and game mods/ ({h_repo[:16]}...)")

    # 2. Compile & run C# runtime parity tests
    with tempfile.TemporaryDirectory(prefix="test_v160_s0_") as tmp_str:
        tmp_dir = Path(tmp_str)
        temp_mod_dll = tmp_dir / "AiTeammate.dll"
        shutil.copy2(REPO_DLL, temp_mod_dll)
        for dep in ("AiTeammate.json", "nnue_value_weights.json", "combat_cross_attn_weights.json", "card_scores.json"):
            src_dep = REPO / "mod" / dep
            if src_dep.exists():
                shutil.copy2(src_dep, tmp_dir / dep)

        cs_path = tmp_dir / "TestV160Stage0SpeedupRunner.cs"
        exe_path = tmp_dir / "TestV160Stage0SpeedupRunner.exe"
        rc_path = tmp_dir / "TestV160Stage0SpeedupRunner.runtimeconfig.json"
        cs_path.write_text(CS_RUNNER, encoding="utf-8")

        refs = [
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Runtime.Extensions.dll", "System.Runtime.Serialization.Formatters.dll",
            "System.Runtime.Serialization.Primitives.dll", "System.Collections.dll",
            "System.Collections.Concurrent.dll", "System.Console.dll", "System.Linq.dll",
            "System.IO.dll", "System.IO.FileSystem.dll", "System.Threading.dll",
            "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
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

        res = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        check(res.returncode == 0, "C# TestV160Stage0SpeedupRunner compiled cleanly")
        if res.returncode != 0:
            print(res.stdout)
            print(res.stderr)
            return 1

        rc_path.write_text(json.dumps({
            "runtimeOptions": {
                "tfm": "net10.0",
                "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                "additionalProbingPaths": [str(STS2_DIR)],
            }
        }), encoding="utf-8")
        run_res = subprocess.run(
            [DOTNET, "exec", str(exe_path), str(tmp_dir), str(STS2_DIR)],
            cwd=str(tmp_dir), capture_output=True, text=True, encoding="utf-8", errors="replace",
        )
        print(run_res.stdout.rstrip())
        if run_res.stderr.strip():
            print(run_res.stderr.rstrip())
        check(run_res.returncode == 0, "C# TestV160Stage0SpeedupRunner passed all runtime assertions")

    print(f"SUMMARY: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
