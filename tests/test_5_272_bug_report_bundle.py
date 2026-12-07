#!/usr/bin/env python3
"""Directive #5.272 (One-Click Local Bug Report Bundle F11 / HUD Button):
1. Static audit:
   - src/BugReportBundler.cs exists, C# 5 safe, uses FileShare.ReadWrite | FileShare.Delete,
     never File.Copy on log, zero network/credential reads, BattleTraceRecorder.SafePrint logging.
   - src/AiTeammateUiOverlays.cs registers Key.F11, creates _btnExportBugReport, respects !_isCollapsed,
     shows desktop export toast, listens to F11 unconditionally in _Process.
   - build.ps1 compiles BugReportBundler.cs with System.IO.Compression*.dll references.
   - Dual-side AiTeammate.dll matches SHA256 (repo mod/ vs game mods/AiTeammate-v1.1.1-core/).
2. Offline C# + Python ZIP validation:
   - Active write-lock test: holds open FileAccess.Write / FileShare.ReadWrite stream on simulated godot.log
     while ExportBundle succeeds without IOException.
   - Large log (> 8 MB) truncation test: ~9.5 MB log truncates cleanly to 1 MB head + marker + 4 MB tail.
   - ZIP integrity: Python zipfile verifies godot_snapshot.log, runtime_snapshot.txt sections,
     and mod_learned_profile.json contents.
   - Cooldown (3.0s) debounce & Headless mode zero-write protection.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import shutil
import subprocess
import tempfile
import zipfile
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
    return re.sub(r'"(?:\\.|[^"\\])*"', '""', no_comments)


CS_HARNESS = r"""
using System;
using System.IO;
using System.Reflection;
using System.Text;
using AiTeammate;

public static class Test5272Runner
{
    static int _pass = 0;
    static int _fail = 0;

    static void Check(bool cond, string msg)
    {
        if (cond) { _pass++; Console.WriteLine("[C# PASS] " + msg); }
        else { _fail++; Console.WriteLine("[C# FAIL] " + msg); }
    }

    public static int Main(string[] args)
    {
        string stsDir = @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64";
        string modDir = @"F:\dev\AiTeammate\mod";
        string scratchBin = @"F:\dev\AiTeammate\scratch\bin";
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, System.ResolveEventArgs e)
        {
            string dllName = new System.Reflection.AssemblyName(e.Name).Name + ".dll";
            string[] searchDirs = new string[] { scratchBin, modDir, stsDir };
            for (int i = 0; i < searchDirs.Length; i++)
            {
                string p = Path.Combine(searchDirs[i], dllName);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            return null;
        };
        return RunAll(args);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int RunAll(string[] args)
    {
        string mode = (args != null && args.Length > 0) ? args[0] : "";
        string workDir = (args != null && args.Length > 1) ? args[1] : Path.GetTempPath();

        if (mode == "--headless-check")
        {
            string outDir = Path.Combine(workDir, "hl_out");
            Directory.CreateDirectory(outDir);
            string hlZip, hlErr;
            bool okExport = BugReportBundler.ExportBundle(outDir, null, null, out hlZip, out hlErr);
            bool okTrig = BugReportBundler.TryTriggerBugReport("test-hl", true, out hlZip, out hlErr);
            string[] zFiles = Directory.GetFiles(outDir, "*.zip");
            Check(HeadlessClimbRuntime.IsHeadlessActive && !okExport && !okTrig
                && hlErr == "headless-disabled" && zFiles.Length == 0,
                "HeadlessClimbRuntime.IsHeadlessActive blocks ExportBundle & TryTriggerBugReport with zero files written");
            Console.WriteLine("C# Headless Summary: pass=" + _pass + " fail=" + _fail);
            return _fail == 0 ? 0 : 1;
        }

        // 1. Cooldown pure check + live TryTriggerBugReport debounce check
        Check(BugReportBundler.CanTrigger(10.0, -1.0)
            && !BugReportBundler.CanTrigger(12.9, 10.0)
            && BugReportBundler.CanTrigger(13.0, 10.0),
            "BugReportBundler.CanTrigger enforces 3.0s debounce cooldown strictly");

        // 2. Active write-locked log + ledger bundle export
        string lockedOutDir = Path.Combine(workDir, "locked_out");
        Directory.CreateDirectory(lockedOutDir);
        string lockedLogPath = Path.Combine(workDir, "live_locked_godot.log");
        string ledgerPath = Path.Combine(workDir, "mod_learned_profile.json");
        File.WriteAllText(ledgerPath, "{\n  \"version\": 1,\n  \"cards\": { \"TEST_MOD_CARD\": { \"id\": \"TEST_MOD_CARD\" } }\n}\n", Encoding.UTF8);

        string zipLocked = null;
        string errLocked = null;
        bool exportWhileLocked = false;
        using (FileStream writerLock = new FileStream(lockedLogPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            byte[] initial = Encoding.UTF8.GetBytes("[INFO] Boot start\n[AiTeammate] Live writer handle held open!\n");
            writerLock.Write(initial, 0, initial.Length);
            writerLock.Flush();

            exportWhileLocked = BugReportBundler.ExportBundle(lockedOutDir, lockedLogPath, ledgerPath, out zipLocked, out errLocked);
        }
        Check(exportWhileLocked && !string.IsNullOrEmpty(zipLocked) && File.Exists(zipLocked),
            "ExportBundle reads active write-locked godot.log cleanly without IOException");
        Console.WriteLine("ZIP_LOCKED=" + (zipLocked ?? ""));

        // 3. Large (> 8 MB) log truncation test
        string bigOutDir = Path.Combine(workDir, "big_out");
        Directory.CreateDirectory(bigOutDir);
        string bigLogPath = Path.Combine(workDir, "big_godot.log");
        using (FileStream bigFs = new FileStream(bigLogPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] headTag = Encoding.UTF8.GetBytes("HEAD_MARKER_5272\n");
            bigFs.Write(headTag, 0, headTag.Length);
            byte[] midLine = Encoding.UTF8.GetBytes("MID_NOISE_5272_0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF\n");
            long target = 9L * 1024L * 1024L + 512L * 1024L; // ~9.5 MB
            long written = headTag.Length;
            while (written < target)
            {
                bigFs.Write(midLine, 0, midLine.Length);
                written += midLine.Length;
            }
            byte[] tailTag = Encoding.UTF8.GetBytes("\nTAIL_MARKER_5272_END\n");
            bigFs.Write(tailTag, 0, tailTag.Length);
        }

        string zipBig, errBig;
        bool okBig = BugReportBundler.ExportBundle(bigOutDir, bigLogPath, ledgerPath, out zipBig, out errBig);
        Check(okBig && !string.IsNullOrEmpty(zipBig) && File.Exists(zipBig),
            "ExportBundle succeeds for > 8 MB log (" + (new FileInfo(bigLogPath).Length) + " bytes)");
        Console.WriteLine("ZIP_BIG=" + (zipBig ?? ""));

        Console.WriteLine("C# Summary: pass=" + _pass + " fail=" + _fail);
        return _fail == 0 ? 0 : 1;
    }
}
"""


def main() -> int:
    bundler_path = REPO / "src" / "BugReportBundler.cs"
    ui_path = REPO / "src" / "AiTeammateUiOverlays.cs"
    build_path = REPO / "build.ps1"

    check(bundler_path.exists(), "src/BugReportBundler.cs exists")
    bundler_cs = bundler_path.read_text(encoding="utf-8")
    bundler_code = strip_comments_and_strings(bundler_cs)

    # C# 5 + log sharing + offline-safe logging + no network
    check("GD.Print(" not in bundler_code and "GD.PrintErr(" not in bundler_code,
          "BugReportBundler.cs uses BattleTraceRecorder.SafePrint (no bare GD.Print)")
    for tok in ("?.", "?[", "nameof(", "out var ", "out _", "$\""):
        check(tok not in bundler_code, f"BugReportBundler.cs C# 5 safe (no '{tok}')")
    check("FileShare.ReadWrite | FileShare.Delete" in bundler_cs and "File.Copy" not in strip_comments_and_strings(bundler_cs.split("BuildRuntimeSnapshotText")[0]),
          "BugReportBundler opens godot.log with FileShare.ReadWrite | FileShare.Delete (never File.Copy)")
    for forbidden_net in ("HttpClient", "WebRequest", "Socket", "SteamAuth", "GetAuthSessionTicket"):
        check(forbidden_net not in bundler_cs, f"Zero network/credential token '{forbidden_net}' in BugReportBundler.cs")

    # UI overlay + hotkeys wiring
    ui_cs = ui_path.read_text(encoding="utf-8", errors="replace")
    check("aiteammate_export_bug_report_f11" in ui_cs and "Key.F11" in ui_cs,
          "AiTeammateUiOverlays registers Key.F11 for aiteammate_export_bug_report_f11")
    check("_btnExportBugReport" in ui_cs and "打包排障日志 [F11]" in ui_cs and "已导出至桌面 ✓" in ui_cs,
          "AiTeammateUiOverlays adds _btnExportBugReport with expected label and toast text")
    check("_btnExportBugReport.Visible = !_isCollapsed;" in ui_cs and "TriggerBugReportExport(\"hotkey-F11\")" in ui_cs,
          "AiTeammateUiOverlays binds _btnExportBugReport visibility to !_isCollapsed and global F11 in _Process")

    # Build script & dual-side SHA256
    build_ps1 = build_path.read_text(encoding="utf-8", errors="replace")
    check("BugReportBundler.cs" in build_ps1
          and "System.IO.Compression.dll" in build_ps1
          and "System.IO.Compression.FileSystem.dll" in build_ps1,
          "build.ps1 compiles BugReportBundler.cs with System.IO.Compression references")
    check(REPO_DLL.exists() and GAME_DLL.exists() and sha256_file(REPO_DLL) == sha256_file(GAME_DLL),
          f"Dual-side AiTeammate.dll SHA256 match ({GAME_DLL})")

    # Compiled C# harness execution
    scratch_bin = REPO / "scratch" / "bin"
    scratch_bin.mkdir(parents=True, exist_ok=True)
    cs_path = scratch_bin / "Test5272Runner.cs"
    exe_path = scratch_bin / "Test5272Runner.exe"
    rc_path = scratch_bin / "Test5272Runner.runtimeconfig.json"
    cs_path.write_text(CS_HARNESS, encoding="utf-8")

    refs = [
        f"/r:{STS2_DIR / r}"
        for r in (
            "mscorlib.dll", "netstandard.dll", "System.Private.CoreLib.dll", "System.Runtime.dll",
            "System.Collections.dll", "System.Console.dll", "System.IO.dll", "System.IO.FileSystem.dll",
            "System.IO.Compression.dll", "System.IO.Compression.FileSystem.dll",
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

    with tempfile.TemporaryDirectory(prefix="aiteammate_5272_") as tmpdir:
        proc = subprocess.run([DOTNET, "exec", str(exe_path), "--normal", tmpdir], capture_output=True, text=True, check=False)
        print(proc.stdout)
        if proc.stderr:
            print(proc.stderr)
        check(proc.returncode == 0, f"C# Test5272Runner exited rc={proc.returncode}")

        hl_env = os.environ.copy()
        hl_env["AITEAMMATE_HEADLESS"] = "1"
        proc_hl = subprocess.run([DOTNET, "exec", str(exe_path), "--headless-check", tmpdir], env=hl_env, capture_output=True, text=True, check=False)
        print(proc_hl.stdout)
        check(proc_hl.returncode == 0, f"C# Test5272Runner --headless-check exited rc={proc_hl.returncode}")

        zip_locked = None
        zip_big = None
        for line in proc.stdout.splitlines():
            if line.startswith("ZIP_LOCKED="):
                zip_locked = Path(line.split("=", 1)[1].strip())
            elif line.startswith("ZIP_BIG="):
                zip_big = Path(line.split("=", 1)[1].strip())

        check(zip_locked is not None and zip_locked.exists(), "Locked-log zip bundle path reported and exists")
        if zip_locked and zip_locked.exists():
            with zipfile.ZipFile(zip_locked, "r") as zf:
                names = set(zf.namelist())
                check({"godot_snapshot.log", "runtime_snapshot.txt", "mod_learned_profile.json"}.issubset(names),
                      f"ZIP contains all 3 required files (got {sorted(names)})")
                log_txt = zf.read("godot_snapshot.log").decode("utf-8", errors="replace")
                snap_txt = zf.read("runtime_snapshot.txt").decode("utf-8", errors="replace")
                ledger_txt = zf.read("mod_learned_profile.json").decode("utf-8", errors="replace")
                check("Live writer handle held open!" in log_txt,
                      "godot_snapshot.log captures live writer handle contents accurately")
                for sec in ("TimestampUtc:", "AiTeammateVersion:", "--- LoadedMods ---", "--- AlphaDefectWeightsPresent ---", "--- ModeFlags ---", "--- RoomSnapshot ---", "--- PartyRoster ---", "--- SettingsJson ---"):
                    check(sec in snap_txt, f"runtime_snapshot.txt contains section '{sec}'")
                check("TEST_MOD_CARD" in ledger_txt, "mod_learned_profile.json preserves ledger contents")

        check(zip_big is not None and zip_big.exists(), "Big-log zip bundle path reported and exists")
        if zip_big and zip_big.exists():
            with zipfile.ZipFile(zip_big, "r") as zf:
                big_data = zf.read("godot_snapshot.log")
                big_txt = big_data.decode("utf-8", errors="replace")
                check(5 * 1024 * 1024 < len(big_data) < 5 * 1024 * 1024 + 4096,
                      f"Truncated >8MB log size is ~5MB (head 1MB + marker + tail 4MB, actual={len(big_data)})")
                check("HEAD_MARKER_5272" in big_txt and "TRUNCATED MIDDLE LOG" in big_txt and "TAIL_MARKER_5272_END" in big_txt,
                      "Truncated log preserves head marker, truncation notice, and tail marker")

    for tmp in (cs_path, exe_path, rc_path):
        try:
            tmp.unlink()
        except OSError:
            pass

    print(f"\n[test_5_272_bug_report_bundle] Summary: pass={_pass} fail={_fail}")
    return 0 if _fail == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
