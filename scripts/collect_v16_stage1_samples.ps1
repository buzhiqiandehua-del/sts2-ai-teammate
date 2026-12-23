# Directive #6.1.1 Task 3 — v1.6.0 Stage 1 one-click 4P batch sample collector
# Usage example (Desktop PowerShell with Steam logged in):
#   powershell -ExecutionPolicy Bypass -File F:\dev\AiTeammate\scripts\collect_v16_stage1_samples.ps1 -StartSeed 10001 -EndSeed 10100

[CmdletBinding()]
param(
    [int]$StartSeed = 10001,
    [int]$EndSeed = 10100,
    [string]$Split = "train_pool",
    [string]$OutDir = "F:\dev\AiTeammate\scratch\exp_v16\stage1_samples",
    [int]$Workers = 3
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$RunnerPy = Join-Path $PSScriptRoot "headless_climb_runner.py"
$VerifierPy = Join-Path $PSScriptRoot "verify_v16_sample_isolation.py"
$VenvPython = Join-Path $RepoRoot "scratch\py312\venv\Scripts\python.exe"
$PythonExe = if (Test-Path $VenvPython) { $VenvPython } else { "python" }

# 1. Hard worker cap check (max 3)
if ($Workers -lt 1 -or $Workers -gt 3) {
    Write-Error "[FAIL] -Workers must be in [1, 3] (hard cap is 3). Got: $Workers"
    exit 2
}

if ($StartSeed -gt $EndSeed) {
    Write-Error "[FAIL] -StartSeed ($StartSeed) must be <= -EndSeed ($EndSeed)."
    exit 2
}

# 2. Hard seed-isolation assertion against Lockbox60 U Clean60 (120 forbidden seeds)
$IsoCheckCode = @"
import sys
sys.path.insert(0, r'$PSScriptRoot')
import verify_v16_sample_isolation as v
forbidden = v.build_forbidden_seeds()
start_s, end_s = int(sys.argv[1]), int(sys.argv[2])
hits = sorted(s for s in range(start_s, end_s + 1) if s in forbidden)
if hits:
    print(f'[FAIL] Requested seed range [{start_s}..{end_s}] intersects FORBIDDEN_SEEDS (Lockbox60 U Clean60): {hits[:15]} (total {len(hits)})', file=sys.stderr)
    sys.exit(2)
print(f'[OK] Seed range [{start_s}..{end_s}] ({end_s - start_s + 1} seeds) has ZERO overlap with FORBIDDEN_SEEDS ({len(forbidden)} seeds).')
"@

& $PythonExe -c $IsoCheckCode $StartSeed $EndSeed
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

# 3. Steam client check
$SteamProc = Get-Process -Name "steam" -ErrorAction SilentlyContinue
if (-not $SteamProc) {
    Write-Host "[FAIL] 未检测到运行中的 Steam 客户端。请在已登录 Steam 的桌面 PowerShell 中运行！" -ForegroundColor Red
    exit 3
}

# 4. Prepare output directory & resume scan (skip already completed seeds)
if (-not (Test-Path $OutDir)) {
    New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
}

$SummaryPath = Join-Path $OutDir "runs_summary.jsonl"
$ResumeScanCode = @"
import glob, json, os, sys
out_dir = sys.argv[1]
summary_path = sys.argv[2]
start_s, end_s = int(sys.argv[3]), int(sys.argv[4])
done = set()

# Check runs_summary.jsonl for completed runs with explicit seed
if os.path.isfile(summary_path):
    with open(summary_path, 'r', encoding='utf-8', errors='replace') as fh:
        for ln in fh:
            ln = ln.strip()
            if not ln:
                continue
            try:
                rec = json.loads(ln)
                s = rec.get('seed')
                if s is not None and rec.get('result') in ('win', 'lose'):
                    done.add(int(str(s).strip()))
            except Exception:
                pass

# Also check exported samples_*.jsonl so partial runs with samples are recognized
for fp in glob.glob(os.path.join(out_dir, 'samples_*.jsonl')):
    with open(fp, 'r', encoding='utf-8', errors='replace') as fh:
        for ln in fh:
            ln = ln.strip()
            if not ln:
                continue
            try:
                rec = json.loads(ln)
                s = rec.get('seed')
                if s is not None:
                    done.add(int(str(s).strip()))
            except Exception:
                pass

remaining = [s for s in range(start_s, end_s + 1) if s not in done]
chunks = []
for s in remaining:
    if not chunks or s != chunks[-1][0] + chunks[-1][1]:
        chunks.append([s, 1])
    else:
        chunks[-1][1] += 1

print(json.dumps({
    'completed_in_range': (end_s - start_s + 1) - len(remaining),
    'remaining_count': len(remaining),
    'chunks': chunks,
}))
"@

$ResumeJson = & $PythonExe -c $ResumeScanCode $OutDir $SummaryPath $StartSeed $EndSeed
if ($LASTEXITCODE -ne 0) {
    Write-Error "[FAIL] Resume scan failed."
    exit 1
}
$ResumeInfo = $ResumeJson | ConvertFrom-Json

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "v1.6.0 Stage 1 4P Sample Collection" -ForegroundColor Cyan
Write-Host "  Seed range : $StartSeed .. $EndSeed"
Write-Host "  Split      : $Split"
Write-Host "  OutDir     : $OutDir"
Write-Host "  Workers    : $Workers (max 3)"
Write-Host "  Completed  : $($ResumeInfo.completed_in_range) (skipped)"
Write-Host "  Remaining  : $($ResumeInfo.remaining_count)"
Write-Host "============================================================" -ForegroundColor Cyan

# 5. Export required environment variables
$env:AITEAMMATE_EXPORT_4P_SAMPLES = "1"
$env:AITEAMMATE_EXPORT_4P_SAMPLES_DIR = $OutDir
$env:AITEAMMATE_EXPORT_4P_SPLIT = $Split
$env:AITEAMMATE_STALL_TIMEOUT_SEC = "360"

# 6. Run headless_climb_runner.py per contiguous remaining seed chunk
if ($ResumeInfo.remaining_count -gt 0) {
    foreach ($chunk in $ResumeInfo.chunks) {
        $chunkStart = [int]$chunk[0]
        $chunkRuns = [int]$chunk[1]
        $chunkEnd = $chunkStart + $chunkRuns - 1
        Write-Host "[collect] Launching chunk [$chunkStart..$chunkEnd] ($chunkRuns runs, workers=$Workers)..." -ForegroundColor Green
        & $PythonExe $RunnerPy `
            --party-size 4 `
            --workers $Workers `
            --timescale 15 `
            --run-timeout-sec 6000 `
            --silence-timeout-sec 240 `
            --stall-timeout 360 `
            --seed-base $chunkStart `
            --runs $chunkRuns `
            --summary-path $SummaryPath
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "[collect] Chunk [$chunkStart..$chunkEnd] exited with code $LASTEXITCODE (proceeding to verification)."
        }
    }
} else {
    Write-Host "[collect] All seeds in [$StartSeed..$EndSeed] already collected; skipping headless run." -ForegroundColor Yellow
}

# 7. Post-collection mandatory seed-isolation & schema verification
Write-Host "[collect] Running post-collection isolation & schema verification..." -ForegroundColor Cyan
& $PythonExe $VerifierPy --dir $OutDir
exit $LASTEXITCODE
