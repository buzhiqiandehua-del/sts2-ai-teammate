#!/usr/bin/env python3
"""Directive v1.2.1-Perf-1 verification suite (test_5_286_perf_hotpath_and_cache):
1. Static source-contract checks, strict C# 5 syntax checks, and dual-side DLL SHA-256 sync.
2. Offline C# Runtime Unit Tests (Test5286Runner against real AiTeammate.dll + sts2.dll):
   - T1: ObserverMode 16ms TTL cache (1000 calls) + InvalidateCache() immediate refresh.
   - T2: Beam BuildBeamStateHash covers all BuildBeamStateKey dimensions without collisions,
         GetEffectiveBeamBudget/TimeBudget (1800/20/90ms vs 600/10/35ms vs Headless 4000/28/0ms),
         and LocalDuoHost per-frame search stagger quota (1 search/frame).
   - T3: HybridHostIsolationPolicy.BuildHealthyVirtualPeerStats reuses ConnectionStats per peerId
         and clears on HybridRoomRoster.Clear.
   - T4: ModTextSemanticScorer avoids GetFormattedText, caches scores, and handles unbound Mod cards safely.
   - T5: PerfDiagTracker returns null below threshold and throttles >= threshold spikes to 1 per 5.0s.
"""

from __future__ import annotations

import hashlib
import json
import re
import shutil
import subprocess
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
STS2_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
REPO_DLL = REPO / "mod" / "AiTeammate.dll"
GAME_MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate-v1.1.1-core")
GAME_DLL = GAME_MOD_DIR / "AiTeammate.dll"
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
    no_comments = re.sub(r"/\*.*?\*/", "", no_comments, flags=re.S)
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


CS_RUNNER = r"""
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Odds;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Unlocks;

class Program
{
    static void Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
        {
            string name = new AssemblyName(e.Name).Name + ".dll";
            string cand = Path.Combine(@"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64", name);
            if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            string candMod = Path.Combine(@"F:\dev\AiTeammate\mod", name);
            if (File.Exists(candMod)) return Assembly.LoadFrom(candMod);
            return null;
        };

        Type runnerType = typeof(Program).Assembly.GetType("Test5286Runner");
        MethodInfo m = runnerType.GetMethod("RunTests", BindingFlags.Public | BindingFlags.Static);
        int rc = (int)m.Invoke(null, null);
        Environment.Exit(rc);
    }
}

public sealed class DummyModTestCard : CardModel
{
    public DummyModTestCard() : base(1, CardType.Attack, CardRarity.Common, TargetType.AnyEnemy, false) { }
    public string DynamicDescription { get { return "Deal {Damage} damage and gain {Block} Block."; } }
}

public static class Test5286Runner
{
    private static int _p = 0;
    private static int _f = 0;

    private static void Check(bool cond, string msg)
    {
        if (cond) { _p++; Console.WriteLine("[PASS] " + msg); }
        else { _f++; Console.WriteLine("[FAIL] " + msg); }
    }

    private static T Uninit<T>() where T : class
    {
        return (T)FormatterServices.GetUninitializedObject(typeof(T));
    }

    private static void SetField(object obj, string name, object val)
    {
        Type t = obj.GetType();
        while (t != null)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            t = t.BaseType;
        }
        throw new MissingFieldException(obj.GetType().FullName, name);
    }

    private static void InitOfflineSubsystems()
    {
        Type mm = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManager");
        Type mms = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModManagerState");
        FieldInfo fState = mm != null ? mm.GetField("<State>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fState != null && mms != null) fState.SetValue(null, Enum.Parse(mms, "Initialized"));

        Type rh = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Helpers.ReflectionHelper");
        FieldInfo fModTypes = rh != null ? rh.GetField("_modTypes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) : null;
        if (fModTypes != null && fModTypes.GetValue(null) == null) fModTypes.SetValue(null, new Type[0]);

        Type ai = typeof(PacketWriter).Assembly.GetType("MegaCrit.Sts2.Core.Modding.AssemblyInfo");
        if (ai != null)
        {
            MethodInfo mAiInit = ai.GetMethod("Init", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (mAiInit != null) mAiInit.Invoke(null, null);
        }
        MessageTypes.Initialize();
        ActionTypes.Initialize();
        ModelDb.Init();
    }

    private static Player MakePlayer(ulong netId, int hp, int block, List<CardModel> handCards)
    {
        Player p = Uninit<Player>();
        SetField(p, "<NetId>k__BackingField", netId);
        Creature c = Uninit<Creature>();
        SetField(c, "_currentHp", hp);
        SetField(c, "_maxHp", 80);
        SetField(c, "_block", block);
        SetField(c, "<Player>k__BackingField", p);
        SetField(p, "<Creature>k__BackingField", c);
        SetField(p, "<Character>k__BackingField", ModelDb.Character<Ironclad>());

        PlayerCombatState pcs = Uninit<PlayerCombatState>();
        CardPile hand = Uninit<CardPile>();
        SetField(hand, "_cards", handCards ?? new List<CardModel>());
        CardPile draw = Uninit<CardPile>();
        SetField(draw, "_cards", new List<CardModel>());
        CardPile discard = Uninit<CardPile>();
        SetField(discard, "_cards", new List<CardModel>());
        SetField(pcs, "<Hand>k__BackingField", hand);
        SetField(pcs, "<DrawPile>k__BackingField", draw);
        SetField(pcs, "<DiscardPile>k__BackingField", discard);
        SetField(p, "<PlayerCombatState>k__BackingField", pcs);
        return p;
    }

    private static Creature MakeEnemy(int hp, int block)
    {
        Creature e = Uninit<Creature>();
        SetField(e, "_currentHp", hp);
        SetField(e, "_maxHp", 80);
        SetField(e, "_block", block);
        return e;
    }

    private static CardModel MakeCard(string entry, int cost, bool upgraded)
    {
        CardModel c = Uninit<DummyModTestCard>();
        SetField(c, "<Id>k__BackingField", new ModelId("CARD", entry));
        SetField(c, "_currentUpgradeLevel", upgraded ? 1 : 0);
        return c;
    }

    public static int RunTests()
    {
        try
        {
            InitOfflineSubsystems();

            // T1: ObserverMode 16ms TTL cache + InvalidateCache
            ObserverMode.ObserverOnlyModeRaw = false;
            ObserverMode.InvalidateCache();
            bool firstObs = ObserverMode.IsObserverOnlyActive();
            Stopwatch swObs = Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++)
            {
                bool v = ObserverMode.IsObserverOnlyActive();
                if (v != firstObs) { Check(false, "T1.1 Consistent cached result across 1000 calls"); break; }
            }
            swObs.Stop();
            Check(!firstObs && swObs.ElapsedMilliseconds < 50,
                "T1.1 ObserverMode 1000 cached calls completed in " + swObs.ElapsedMilliseconds + "ms");

            ObserverMode.ObserverOnlyModeRaw = true;
            ObserverMode.InvalidateCache();
            bool afterInv = ObserverMode.IsObserverOnlyActive();
            Check(afterInv, "T1.2 ObserverMode.InvalidateCache() immediately reflects ObserverOnlyModeRaw=true");
            ObserverMode.ObserverOnlyModeRaw = false;
            ObserverMode.InvalidateCache();

            // T2: Beam BuildBeamStateHash equivalence + budget + stagger
            CardModel strikeA = MakeCard("STRIKE_IRONCLAD", 1, false);
            CardModel strikeUpg = MakeCard("STRIKE_IRONCLAD", 1, true);
            CardModel defend = MakeCard("DEFEND_IRONCLAD", 1, false);
            Creature enemy1 = MakeEnemy(40, 0);

            CombatState cs = Uninit<CombatState>();
            SetField(cs, "_enemies", new List<Creature> { enemy1 });

            var simBase = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimActorBlock = 0 };
            var simEnergy2 = new LearnedValueStore.SimCombatOverlay { SimEnergy = 2, SimActorBlock = 0 };
            var simBlk5 = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimActorBlock = 5 };
            var simVuln = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimActorBlock = 0 };
            simVuln.SimAddedVulnerable.Add(enemy1);
            var simDmg = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3, SimActorBlock = 0 };
            simDmg.SimExtraDamage[enemy1] = 6;

            Player pHandA = MakePlayer(2UL, 60, 0, new List<CardModel> { strikeA, defend });
            Player pHandUpg = MakePlayer(2UL, 60, 0, new List<CardModel> { strikeUpg, defend });
            Player pHandSwapped = MakePlayer(2UL, 60, 0, new List<CardModel> { defend, strikeA });

            Type bnType = typeof(NativeTacticalRlEngine).GetNestedType("BeamNode", BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo mKey = typeof(NativeTacticalRlEngine).GetMethod("BuildBeamStateKey", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mHash = typeof(NativeTacticalRlEngine).GetMethod("BuildBeamStateHash", BindingFlags.Public | BindingFlags.Static);
            Check(bnType != null && mKey != null && mHash != null, "T2.0 BeamNode/BuildBeamStateKey/BuildBeamStateHash found");

            object nBase = Activator.CreateInstance(bnType); SetField(nBase, "Sim", simBase);
            object nEnergy2 = Activator.CreateInstance(bnType); SetField(nEnergy2, "Sim", simEnergy2);
            object nBlk5 = Activator.CreateInstance(bnType); SetField(nBlk5, "Sim", simBlk5);
            object nVuln = Activator.CreateInstance(bnType); SetField(nVuln, "Sim", simVuln);
            object nDmg = Activator.CreateInstance(bnType); SetField(nDmg, "Sim", simDmg);

            long hBase = (long)mHash.Invoke(null, new object[] { cs, pHandA, nBase });
            long hEnergy2 = (long)mHash.Invoke(null, new object[] { cs, pHandA, nEnergy2 });
            long hBlk5 = (long)mHash.Invoke(null, new object[] { cs, pHandA, nBlk5 });
            long hVuln = (long)mHash.Invoke(null, new object[] { cs, pHandA, nVuln });
            long hDmg = (long)mHash.Invoke(null, new object[] { cs, pHandA, nDmg });
            long hUpg = (long)mHash.Invoke(null, new object[] { cs, pHandUpg, nBase });
            long hSwapped = (long)mHash.Invoke(null, new object[] { cs, pHandSwapped, nBase });

            var distinctHashes = new HashSet<long> { hBase, hEnergy2, hBlk5, hVuln, hDmg, hUpg };
            Check(distinctHashes.Count == 6,
                "T2.1 BuildBeamStateHash distinguishes energy/block/vuln/damage/upgraded states cleanly (6/6 distinct)");
            Check(hSwapped == hBase,
                "T2.2 BuildBeamStateHash is order-independent for identical hand multiset");

            // Budget checks
            FieldInfo fHlRes = typeof(HeadlessClimbRuntime).GetField("_headlessResolved", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fHlVal = typeof(HeadlessClimbRuntime).GetField("_headlessValue", BindingFlags.NonPublic | BindingFlags.Static);
            bool prevHeadless = HeadlessClimbRuntime.IsHeadlessActive;
            bool prevHighPerf = FlowCoordinator.HighPerformanceCombatAi;
            try
            {
                if (fHlRes != null) fHlRes.SetValue(null, true);
                if (fHlVal != null) fHlVal.SetValue(null, false);
                FlowCoordinator.HighPerformanceCombatAi = true;
                int nHp, wHp;
                NativeTacticalRlEngine.GetEffectiveBeamBudget(cs, out nHp, out wHp);
                double tHp = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
                Check(nHp == 1800 && wHp == 20 && tHp == 90.0,
                    "T2.3 Rendered HighPerf budget = 1800 / 20 / 90.0ms (got " + nHp + "/" + wHp + "/" + tHp + ")");

                FlowCoordinator.HighPerformanceCombatAi = false;
                int nSm, wSm;
                NativeTacticalRlEngine.GetEffectiveBeamBudget(cs, out nSm, out wSm);
                double tSm = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
                Check(nSm == 600 && wSm == 10 && tSm == 35.0,
                    "T2.4 Rendered Smooth budget = 600 / 10 / 35.0ms (got " + nSm + "/" + wSm + "/" + tSm + ")");

                if (fHlVal != null) fHlVal.SetValue(null, true);
                int nHl, wHl;
                NativeTacticalRlEngine.GetEffectiveBeamBudget(cs, out nHl, out wHl);
                double tHl = NativeTacticalRlEngine.GetEffectiveBeamTimeBudgetMs();
                Check(nHl == 4000 && wHl == 28 && tHl == 0.0,
                    "T2.5 Headless budget preserved = 4000 / 28 / 0.0ms");
            }
            finally
            {
                if (fHlVal != null) fHlVal.SetValue(null, prevHeadless);
                FlowCoordinator.HighPerformanceCombatAi = prevHighPerf;
            }

            // Stagger quota checks
            if (fHlVal != null) fHlVal.SetValue(null, false);
            try
            {
                LocalDuoHost.ResetPerFrameSearchQuota();
                bool q1 = LocalDuoHost.TryConsumePerFrameSearchQuota();
                bool q2 = LocalDuoHost.TryConsumePerFrameSearchQuota();
                LocalDuoHost.ResetPerFrameSearchQuota();
                bool q3 = LocalDuoHost.TryConsumePerFrameSearchQuota();
                Check(q1 && !q2 && q3,
                    "T2.6 Per-frame search stagger allows 1 search/frame and resets on next frame");
            }
            finally
            {
                if (fHlVal != null) fHlVal.SetValue(null, prevHeadless);
            }

            // T3: ConnectionStats reuse and clear
            ulong bot1 = HybridRoomRoster.GetVirtualBotNetIdForSlot(1);
            HybridRoomRoster.Clear("t3-init");
            ConnectionStats st1 = HybridHostIsolationPolicy.BuildHealthyVirtualPeerStats(bot1);
            ConnectionStats st2 = HybridHostIsolationPolicy.BuildHealthyVirtualPeerStats(bot1);
            Check(st1 != null && object.ReferenceEquals(st1, st2),
                "T3.1 BuildHealthyVirtualPeerStats reuses same ConnectionStats instance for same peerId");
            HybridRoomRoster.Clear("t3-clear");
            ConnectionStats st3 = HybridHostIsolationPolicy.BuildHealthyVirtualPeerStats(bot1);
            Check(st3 != null && !object.ReferenceEquals(st1, st3),
                "T3.2 HybridRoomRoster.Clear clears cached ConnectionStats");
            HybridRoomRoster.Clear("t3-done");

            // T4: ModTextSemanticScorer cache & safe raw text extraction
            DummyModTestCard dummyMod = Uninit<DummyModTestCard>();
            SetField(dummyMod, "<Id>k__BackingField", new ModelId("CARD", "MOD_TEST_STRIKE"));
            double ms1 = ModTextSemanticScorer.GetOrComputeCardScore(dummyMod);
            double ms2 = ModTextSemanticScorer.GetOrComputeCardScore(dummyMod);
            Check(ms1 == ms2 && ms1 > 0.0,
                "T4.1 ModTextSemanticScorer safely scores unbound Mod card via GetRawText and hits cache (" + ms1 + ")");

            // T5: PerfDiagTracker threshold & 5s throttle
            PerfDiagTracker.Reset();
            string pBelow = PerfDiagTracker.TryFormatSpike("Tick", 11.9, 0, 100.0, PerfDiagTracker.TickThresholdMs);
            string pFire = PerfDiagTracker.TryFormatSpike("BeamSearch", 45.2, 123, 100.0, PerfDiagTracker.BeamThresholdMs);
            string pThrottled = PerfDiagTracker.TryFormatSpike("BeamSearch", 60.0, 200, 104.0, PerfDiagTracker.BeamThresholdMs);
            string pAfter = PerfDiagTracker.TryFormatSpike("BeamSearch", 50.1, 150, 105.5, PerfDiagTracker.BeamThresholdMs);
            Check(pBelow == null, "T5.1 PerfDiagTracker emits null below threshold");
            Check(pFire == "[AiTeammate][PerfDiag] kind=BeamSearch ms=45.2 nodes=123",
                "T5.2 PerfDiagTracker formats expected diagnostic line above threshold");
            Check(pThrottled == null, "T5.3 PerfDiagTracker enforces 5.0s throttle");
            Check(pAfter != null && pAfter.Contains("ms=50.1"), "T5.4 PerfDiagTracker emits again after 5.0s");

            Console.WriteLine(string.Format("SUMMARY: pass={0} fail={1}", _p, _f));
            return _f == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL: " + ex);
            return 2;
        }
    }
}
"""


def main() -> int:
    print("=== Static Contracts & C# 5 Audit (test_5_286_perf_hotpath_and_cache) ===")

    # 1. Dual-side DLL sync
    check(REPO_DLL.exists() and GAME_DLL.exists(), "Both repo & game mod AiTeammate.dll exist")
    if REPO_DLL.exists() and GAME_DLL.exists():
        h_repo = sha256_file(REPO_DLL)
        h_game = sha256_file(GAME_DLL)
        check(h_repo == h_game, f"Dual-side DLL SHA-256 match ({h_repo[:16]}...)")

    # 2. Strict C# 5 check on touched files
    for p in [
        REPO / "src" / "ObserverMode.cs",
        REPO / "src" / "ModAdaptive" / "ModTextSemanticScorer.cs",
        REPO / "src" / "PerfDiagTracker.cs",
        REPO / "src" / "HybridMultiplayerHostBridge.cs",
        REPO / "src" / "AiTeammateUiOverlays.cs",
    ]:
        txt = strip_comments_and_strings(p.read_text(encoding="utf-8"))
        check("?." not in txt and "?[" not in txt and "$(" not in txt and "out var " not in txt and "out _" not in txt,
              f"Strict C# 5 clean in {p.name}")

    # 3. Static contracts
    cs_obs = (REPO / "src" / "ObserverMode.cs").read_text(encoding="utf-8")
    check("InvalidateCache()" in cs_obs and "CacheTtlTicks" in cs_obs and "EnsureRunManagerReflection()" in cs_obs,
          "ObserverMode implements 16ms TTL cache, InvalidateCache(), and static RunManager reflection cache")

    cs_mod_text = (REPO / "src" / "ModAdaptive" / "ModTextSemanticScorer.cs").read_text(encoding="utf-8")
    check("GetFormattedText" not in strip_comments_and_strings(cs_mod_text) and "GetRawText" in cs_mod_text,
          "ModTextSemanticScorer eliminates GetFormattedText calls and uses GetRawText")

    cs_ui = (REPO / "src" / "AiTeammateUiOverlays.cs").read_text(encoding="utf-8")
    check("if (!FlowCoordinator.FloatingEndTurnEnabled)" in cs_ui,
          "FloatingEndTurnOverlay._Process fast-exits when FloatingEndTurnEnabled is false")

    cs_duo = (REPO / "src" / "LocalDuoHost.cs").read_text(encoding="utf-8")
    check("!(rs.CurrentRoom is MegaCrit.Sts2.Core.Rooms.TreasureRoom)" in cs_duo,
          "PollRenderedTreasureRoomRelicPick early-exits outside TreasureRoom")

    # 4. Compile & run C# offline suite
    bin_dir = REPO / "scratch" / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    cs_path = bin_dir / "Test5286Runner.cs"
    exe_dll = bin_dir / "Test5286Runner.exe"
    rc_path = bin_dir / "Test5286Runner.runtimeconfig.json"
    cs_path.write_text(CS_RUNNER, encoding="utf-8")

    refs = [
        "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
        "System.Collections.dll", "System.Console.dll", "System.Linq.dll",
        "System.Runtime.Serialization.Formatters.dll", "System.Runtime.Serialization.Primitives.dll",
        "GodotSharp.dll", "sts2.dll", "0Harmony.dll",
    ]
    args = [CSC, "/nologo", "/nostdlib", "/noconfig", "/target:exe",
            "/nowarn:1685,1701,1702,1591,0618", "/utf8output", "/codepage:65001",
            f"/out:{exe_dll}", f"/r:{REPO_DLL}"]
    for r in refs:
        rp = STS2_DIR / r
        if rp.exists():
            args.append(f"/r:{rp}")
    args.append(str(cs_path))

    comp = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")
    check(comp.returncode == 0, "Offline Test5286Runner compiles cleanly under csc.exe (C# 5)")
    if comp.returncode != 0:
        print(comp.stdout)
        print(comp.stderr)
        return 1

    rc_path.write_text(json.dumps({
        "runtimeOptions": {
            "tfm": "net10.0",
            "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
            "rollForward": "LatestMajor"
        }
    }), encoding="utf-8")

    shutil.copy2(REPO_DLL, bin_dir / "AiTeammate.dll")
    run = subprocess.run([
        DOTNET, "exec",
        "--additionalprobingpath", str(STS2_DIR),
        "--additionalprobingpath", str(REPO_DLL.parent),
        str(exe_dll),
    ], cwd=bin_dir, capture_output=True, text=True, encoding="utf-8", errors="replace")
    print(run.stdout)
    if run.stderr:
        print(run.stderr)
    check(run.returncode == 0, "Test5286Runner runtime checks all passed (exit code 0)")

    print(f"=== PYTHON HARNESS SUMMARY: pass={_pass} fail={_fail} ===")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
