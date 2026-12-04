#!/usr/bin/env python3
"""Directive #5.249 verification suite:
Part 1 (Offline Mod ALC Simulation):
  Runs inside a .NET console host whose AppContext.BaseDirectory contains NO OnnxRuntime
  DLLs, loads `mods/AiTeammate/AiTeammate.dll` via a custom AssemblyLoadContext (mirroring
  Godot 4's mod loader), and verifies managed `Microsoft.ML.OnnxRuntime.dll`, native
  `onnxruntime.dll`, and FP32 `EvaluateFrame` inference succeed cleanly.

Part 2 (Real Godot 1-Run Headless Smoke Gate, requires Steam client in active user session):
  1. Runs 1 short IRONCLAD + IRONCLAD headless climb (--runs 1 --workers 1 --timescale 15 --max-floors 3).
  2. Asserts worker log contains:
     - `[AiTeammate][AlphaDefect] startup backend=alphadefect`
     - `[AiTeammate][AlphaDefect] session_loaded char=IRONCLAD`
     - `[AiTeammate][AlphaDefect] oov_summary`
     - ZERO `AlphaDefect` fallback lines, `FileNotFoundException`, or `DllNotFoundException`.
  3. Asserts newly created MacroTraces JSONL contains >= 1 record with
     `source == "alphadefect_onnx"`, `ad_logit`, `ad_value`, and `ad_oov_count`.
"""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(r"F:\dev\AiTeammate")
RUNNER = REPO / "scripts" / "headless_climb_runner.py"
GAME_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64")
MOD_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate")
RITSU_DIR = Path(r"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\STS2.RitsuLib.0.6.12.github")
CSC_EXE = Path(r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe")
DOTNET_EXE = Path(r"C:\Program Files\dotnet\dotnet.exe")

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


def run_mod_alc_simulation(tmp_dir: Path) -> None:
    alc_dir = tmp_dir / "alc_host"
    alc_dir.mkdir(parents=True, exist_ok=True)
    cs_path = alc_dir / "AlcProbe.cs"
    exe_path = alc_dir / "AlcProbe.exe"
    rc_path = alc_dir / "AlcProbe.runtimeconfig.json"

    cs_src = f'''using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

public class GodotModSimAlc : AssemblyLoadContext
{{
    private readonly string _gameDir;
    private readonly string _ritsuDir;

    public GodotModSimAlc(string gameDir, string ritsuDir) : base("GodotModSim", false)
    {{
        _gameDir = gameDir;
        _ritsuDir = ritsuDir;
    }}

    protected override Assembly Load(AssemblyName assemblyName)
    {{
        string simple = assemblyName.Name;
        string pGame = Path.Combine(_gameDir, simple + ".dll");
        if (File.Exists(pGame)) return LoadFromAssemblyPath(pGame);
        string pRitsu = Path.Combine(_ritsuDir, simple + ".dll");
        if (File.Exists(pRitsu)) return LoadFromAssemblyPath(pRitsu);
        return null;
    }}
}}

public static class AlcProbeProgram
{{
    public static int Main(string[] args)
    {{
        Environment.SetEnvironmentVariable("AITEAMMATE_MACRO_BACKEND", "alphadefect");
        Environment.SetEnvironmentVariable("AITEAMMATE_ORT_NATIVE_PATH", null);
        string gameDir = @"{GAME_DIR}";
        string ritsuDir = @"{RITSU_DIR}";
        string modDll = @"{MOD_DIR / 'AiTeammate.dll'}";

        Console.WriteLine("HasORTInAppBase=" + File.Exists(Path.Combine(AppContext.BaseDirectory, "Microsoft.ML.OnnxRuntime.dll")));
        GodotModSimAlc alc = new GodotModSimAlc(gameDir, ritsuDir);
        Assembly modAsm = alc.LoadFromAssemblyPath(modDll);
        Type ortBoot = modAsm.GetType("AiTeammate.AlphaDefect.OrtNativeBootstrap", true);
        ortBoot.GetMethod("EnsureManagedAssemblyResolverRegistered").Invoke(null, null);
        ortBoot.GetMethod("LogStartupBannerIfSelected").Invoke(null, null);

        Type mgr = modAsm.GetType("AiTeammate.AlphaDefect.AlphaDefectSessionManager", true);
        MethodInfo getForChar = mgr.GetMethod("GetOrLoadForCharacter", BindingFlags.Public | BindingFlags.Static);
        object sess = getForChar.Invoke(null, new object[] {{ "IRONCLAD" }});
        Console.WriteLine("SessionLoaded=" + (sess != null));
        Console.WriteLine("ResolvedManaged=" + ortBoot.GetProperty("ResolvedManagedPath").GetValue(null));
        Console.WriteLine("ResolvedNative=" + ortBoot.GetProperty("ResolvedNativePath").GetValue(null));
        Console.WriteLine("LastError=" + ortBoot.GetProperty("LastError").GetValue(null));
        if (sess == null) return 2;

        Type frameType = modAsm.GetType("AiTeammate.AlphaDefect.MacroEncodedFrame", true);
        object frame = Activator.CreateInstance(frameType);
        frameType.GetField("Header").SetValue(frame, new long[34]);
        frameType.GetField("NumTokens").SetValue(frame, 2);
        frameType.GetField("NumCands").SetValue(frame, 2);
        frameType.GetField("TokInts").SetValue(frame, new long[2 * 5]);
        frameType.GetField("TokFeats").SetValue(frame, new float[2 * 22]);
        frameType.GetField("CandInts").SetValue(frame, new long[2 * 5]);
        frameType.GetField("CandFeats").SetValue(frame, new float[2 * 14]);
        frameType.GetField("CandidateLabels").SetValue(frame, new string[] {{ "CAND_A", "ALT:SKIP" }});

        Type engType = modAsm.GetType("AiTeammate.AlphaDefect.AlphaDefectMacroEngine", true);
        MethodInfo evalFrame = engType.GetMethod("EvaluateFrame", BindingFlags.Public | BindingFlags.Static);
        object res = evalFrame.Invoke(null, new object[] {{ sess, frame }});
        bool ok = (bool)res.GetType().GetField("Success").GetValue(res);
        double logit = (double)res.GetType().GetField("ChosenLogit").GetValue(res);
        double val = (double)res.GetType().GetField("StateValue").GetValue(res);
        string err = (string)res.GetType().GetField("FallbackReason").GetValue(res);
        Console.WriteLine("EvalSuccess=" + ok + " Logit=" + logit.ToString("F4") + " Value=" + val.ToString("F4") + " Err=" + err);
        return ok ? 0 : 3;
    }}
}}
'''
    cs_path.write_text(cs_src, encoding="utf-8")
    rc_path.write_text(
        json.dumps(
            {
                "runtimeOptions": {
                    "tfm": "net10.0",
                    "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"},
                }
            },
            indent=2,
        ),
        encoding="utf-8",
    )

    comp = subprocess.run(
        [
            str(CSC_EXE),
            "/nologo",
            "/target:exe",
            "/noconfig",
            "/nostdlib",
            f"/out:{exe_path}",
            f"/r:{GAME_DIR / 'System.Runtime.dll'}",
            f"/r:{GAME_DIR / 'System.Console.dll'}",
            f"/r:{GAME_DIR / 'System.Runtime.Loader.dll'}",
            f"/r:{GAME_DIR / 'System.Private.CoreLib.dll'}",
            str(cs_path),
        ],
        capture_output=True,
        text=True,
        check=False,
    )
    check(comp.returncode == 0, f"ALC simulation probe compiled cleanly (rc={comp.returncode})")
    if comp.returncode != 0:
        print(comp.stdout)
        print(comp.stderr)
        return

    run = subprocess.run([str(DOTNET_EXE), "exec", str(exe_path)], capture_output=True, text=True, check=False)
    out = (run.stdout or "") + "\n" + (run.stderr or "")
    print(out.strip())
    check(run.returncode == 0, f"GodotModSimAlc probe exited with rc={run.returncode}")
    check("HasORTInAppBase=False" in out, "Host AppBase has zero OnnxRuntime DLLs (isolated ALC)")
    check("[AiTeammate][AlphaDefect] startup backend=alphadefect" in out,
          "ALC probe logged `[AiTeammate][AlphaDefect] startup backend=alphadefect`")
    check("[AiTeammate][AlphaDefect] session_loaded char=IRONCLAD" in out,
          "ALC probe logged `[AiTeammate][AlphaDefect] session_loaded char=IRONCLAD`")
    check(f"ResolvedManaged={MOD_DIR / 'Microsoft.ML.OnnxRuntime.dll'}" in out,
          "ALC resolved managed Microsoft.ML.OnnxRuntime.dll from mods/AiTeammate/")
    check(f"ResolvedNative={MOD_DIR / 'onnxruntime.dll'}" in out,
          "ALC resolved native onnxruntime.dll from mods/AiTeammate/")
    check("EvalSuccess=True" in out, "ALC probe ran FP32 EvaluateFrame forward pass cleanly")


def main() -> int:
    with tempfile.TemporaryDirectory(prefix="test_5_249_", ignore_cleanup_errors=True) as tmp:
        tmp_dir = Path(tmp)
        run_mod_alc_simulation(tmp_dir)

        summary_path = tmp_dir / "headless_runs.jsonl"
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
            "--timescale", "15",
            "--p1", "IRONCLAD",
            "--p2", "IRONCLAD",
            "--max-floors", "3",
            "--macro-backend", "alphadefect",
            "--summary-path", str(summary_path),
        ]
        print("[test_5_249] Running real Godot headless smoke command:")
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
            # Clean up any SlayTheSpire2 child spawned by runner inside this timed-out attempt
            if os.name == "nt":
                subprocess.run(["taskkill", "/F", "/IM", "SlayTheSpire2.exe"], capture_output=True, check=False)

        check((not timed_out) and rc == 0, f"headless_climb_runner exited with rc={rc} timed_out={timed_out}")

        worker_logs = sorted(tmp_dir.glob("headless_batch_*.log"))
        check(len(worker_logs) >= 1, f"Worker log generated in temp summary dir (count={len(worker_logs)})")
        log_text = "\n".join(p.read_text(encoding="utf-8", errors="replace") for p in worker_logs)

        if "Steamworks initialization failed!" in log_text or "Steam is running: False" in log_text:
            print("[BLOCKED] SlayTheSpire2 failed Steamworks initialization (Steam client not running in active OS user session); mod loading was halted by STS2's Steam error popup before AiTeammate could initialize.")

        check("[AiTeammate][AlphaDefect] startup backend=alphadefect" in log_text,
              "Worker log contains `[AiTeammate][AlphaDefect] startup backend=alphadefect`")
        check("[AiTeammate][AlphaDefect] session_loaded char=IRONCLAD" in log_text,
              "Worker log contains `[AiTeammate][AlphaDefect] session_loaded char=IRONCLAD`")
        check("[AiTeammate][AlphaDefect] oov_summary" in log_text,
              "Worker log contains `[AiTeammate][AlphaDefect] oov_summary`")

        bad_ad_lines = [
            ln.strip()
            for ln in log_text.splitlines()
            if "[AiTeammate][AlphaDefect]" in ln and ("fallback" in ln.lower() or "error" in ln.lower())
        ]
        bad_exc_lines = [
            ln.strip()
            for ln in log_text.splitlines()
            if "FileNotFoundException" in ln or "DllNotFoundException" in ln
        ]
        check(len(bad_ad_lines) == 0, f"Zero AlphaDefect fallback/error lines in worker log (found={bad_ad_lines})")
        check(len(bad_exc_lines) == 0, f"Zero FileNotFoundException / DllNotFoundException lines (found={bad_exc_lines[:3]})")

        macro_files = sorted(macro_dir.glob("*.jsonl"))
        check(len(macro_files) >= 1, f"MacroTraces JSONL file created (count={len(macro_files)})")

        ad_decisions = []
        total_records = 0
        for mf in macro_files:
            for ln in mf.read_text(encoding="utf-8", errors="replace").splitlines():
                ln = ln.strip()
                if not ln:
                    continue
                total_records += 1
                try:
                    rec = json.loads(ln)
                except json.JSONDecodeError:
                    continue
                if rec.get("source") == "alphadefect_onnx":
                    ad_decisions.append(rec)

        check(len(ad_decisions) >= 1,
              f"MacroTraces recorded >= 1 `source == alphadefect_onnx` decision (found={len(ad_decisions)}/{total_records})")
        if ad_decisions:
            sample = ad_decisions[0]
            has_attr = (
                isinstance(sample.get("ad_logit"), (int, float))
                and isinstance(sample.get("ad_value"), (int, float))
                and isinstance(sample.get("ad_oov_count"), int)
            )
            check(has_attr,
                  f"Sample alphadefect_onnx record has ad_logit/ad_value/ad_oov_count: kind={sample.get('kind')} chosen={sample.get('chosen')} ad_logit={sample.get('ad_logit')} ad_value={sample.get('ad_value')}")
        else:
            check(False, "Sample alphadefect_onnx record missing")

        if _fail > 0:
            print("=== Worker Log Tail (last 40 lines) ===")
            for ln in log_text.splitlines()[-40:]:
                print("  " + ln)

    print(f"RESULT: pass={_pass} fail={_fail}")
    if _fail == 0:
        print("[ALL PASS] test_5_249.py")
        return 0
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
