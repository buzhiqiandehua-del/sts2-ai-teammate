# AiTeammate v1.2.0 Release Packaging Script
# Produces two zips with a FLAT layout (files at zip root), byte-compatible with the
# historical AiTeammate-vX.Y.Z-core.zip structure so existing users can overwrite in place:
#   AiTeammate-v1.2.0-Full.zip      -> full out-of-the-box set (incl. 6 macro FP16 ONNX + ORT native)
#   AiTeammate-v1.2.0-CoreOnly.zip  -> light overwrite package (no ONNX weights, no ORT native libs)
[CmdletBinding()]
param(
    [string]$Version = "1.2.0",
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $RepoRoot "dist" }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

$ModDir  = Join-Path $RepoRoot "mod"
$OrtDir  = Join-Path $RepoRoot "lib\onnxruntime"
$AdDir   = Join-Path $RepoRoot "ml\alphadefect"

$FullStage = Join-Path $OutDir "_stage_full"
$CoreStage = Join-Path $OutDir "_stage_core"
foreach ($s in @($FullStage, $CoreStage)) {
    if (Test-Path $s) { Remove-Item -Path $s -Recurse -Force }
    New-Item -ItemType Directory -Path $s -Force | Out-Null
}

# ---------------------------------------------------------------- file lists
$CoreModFiles = @(
    "AiTeammate.dll",
    "AiTeammate.json",
    "combat_cross_attn_weights.json",
    "cross_attn_draft_weights.json",
    "deepsets_draft_weights.json",
    "nnue_value_weights.json"
)
# Default settings template ships ONLY in the Full package. CoreOnly is an in-place
# overwrite for existing v1.1.x users, so it must NOT carry aiteammate_settings.json:
# dropping it in would silently clobber the player's personal configuration.
$FullOnlyModFiles = @("aiteammate_settings.json")
$OrtManagedFiles = @("Microsoft.ML.OnnxRuntime.dll")
$OrtNativeFiles  = @("onnxruntime.dll", "onnxruntime_providers_shared.dll")
$AdMetaFiles = @(
    "vocab_defect_v19.json", "macro_defect_v19_meta.json",
    "vocab_regent_v20.json", "macro_regent_v20_meta.json",
    "vocab_silent_v23.json", "macro_silent_v23_meta.json",
    "vocab_fool_v27.json", "macro_fool_v27_meta.json",
    "vocab_ironclad_v28.json", "macro_ironclad_v28_meta.json",
    "vocab_necrobinder_v28.json", "macro_necrobinder_v28_meta.json"
)
$AdWeightFiles = @(
    "macro_defect_v19_fp16.onnx",
    "macro_regent_v20_fp16.onnx",
    "macro_silent_v23_fp16.onnx",
    "macro_fool_v27_fp16.onnx",
    "macro_ironclad_v28_fp16.onnx",
    "macro_necrobinder_v28_fp16.onnx"
)
$DocFiles = @("LICENSE", "THIRD_PARTY_LICENSES.txt", "README.md")

function Copy-Required([string]$src, [string]$dstDir, [string]$label) {
    if (-not (Test-Path $src)) { throw "Missing required $label : $src (run .\build.ps1 first)" }
    Copy-Item -Path $src -Destination (Join-Path $dstDir (Split-Path -Leaf $src)) -Force
}

# ---------------------------------------------------------------- stage: CoreOnly
foreach ($f in $CoreModFiles)   { Copy-Required (Join-Path $ModDir $f) $CoreStage "core mod file" }
foreach ($f in $OrtManagedFiles) {
    $p = Join-Path $OrtDir $f
    if (-not (Test-Path $p)) { $p = Join-Path $ModDir $f }
    Copy-Required $p $CoreStage "ONNX Runtime managed file"
}
foreach ($f in $AdMetaFiles)    { Copy-Required (Join-Path $AdDir $f) $CoreStage "AlphaDefect vocab/meta file" }
foreach ($f in $DocFiles)       { Copy-Required (Join-Path $RepoRoot $f) $CoreStage "repo doc" }

# ---------------------------------------------------------------- stage: Full (= CoreOnly + ORT native + ONNX weights)
Copy-Item -Path (Join-Path $CoreStage "*") -Destination $FullStage -Force
foreach ($f in $FullOnlyModFiles) { Copy-Required (Join-Path $ModDir $f) $FullStage "full-only mod file" }
foreach ($f in $OrtNativeFiles) {
    $p = Join-Path $OrtDir $f
    if (-not (Test-Path $p)) { $p = Join-Path $ModDir $f }
    Copy-Required $p $FullStage "ONNX Runtime native file"
}
foreach ($f in $AdWeightFiles)  { Copy-Required (Join-Path $AdDir $f) $FullStage "AlphaDefect FP16 ONNX weight" }

# ---------------------------------------------------------------- dirty-file / frozen-asset compliance
$ForbiddenPatterns = @(
    "*.pdb", "*.log", "*.zip", "*.py", "*.ps1", "*.cs", "*.exe", "*.dmp", "*.bak",
    "mod_learned_profile.json", "learned_values.json", "*catalog*.json",
    "sts2.dll", "SpireStrategist.dll", "CombatSolver.dll", "STS2-RitsuLib.dll", "0Harmony.dll"
)
$ForbiddenDirs = @(".workbuddy", "scratch", "tests", "tools", "logs", "__pycache__")
foreach ($st in @($FullStage, $CoreStage)) {
    foreach ($pat in $ForbiddenPatterns) {
        $hits = Get-ChildItem -Path $st -Recurse -Filter $pat -ErrorAction SilentlyContinue
        if ($hits) { throw "Compliance error: forbidden file '$pat' in $st -> $($hits.FullName -join ', ')" }
    }
    foreach ($d in $ForbiddenDirs) {
        $hits = Get-ChildItem -Path $st -Recurse -Directory -Filter $d -ErrorAction SilentlyContinue
        if ($hits) { throw "Compliance error: forbidden directory '$d' in $st" }
    }
    if (Get-ChildItem -Path $st -Recurse -Directory -ErrorAction SilentlyContinue) {
        throw "Compliance error: $st must be flat (found sub-directories)"
    }
}
# CoreOnly must never carry the player's settings file (overwrite-safety contract).
if (Test-Path (Join-Path $CoreStage "aiteammate_settings.json")) {
    throw "Compliance error: CoreOnly must not contain aiteammate_settings.json"
}
if (-not (Test-Path (Join-Path $FullStage "aiteammate_settings.json"))) {
    throw "Compliance error: Full must contain the default aiteammate_settings.json template"
}

# ---------------------------------------------------------------- compress
$FullZip = Join-Path $OutDir "AiTeammate-v$Version-Full.zip"
$CoreZip = Join-Path $OutDir "AiTeammate-v$Version-CoreOnly.zip"
foreach ($z in @($FullZip, $CoreZip)) { if (Test-Path $z) { Remove-Item -Path $z -Force } }

Compress-Archive -Path (Join-Path $FullStage "*") -DestinationPath $FullZip -CompressionLevel Optimal
Compress-Archive -Path (Join-Path $CoreStage "*") -DestinationPath $CoreZip -CompressionLevel Optimal

# ---------------------------------------------------------------- verify: DLL SHA inside zip == mod/AiTeammate.dll
Add-Type -AssemblyName System.IO.Compression.FileSystem
$RepoDllSha = (Get-FileHash -Path (Join-Path $ModDir "AiTeammate.dll") -Algorithm SHA256).Hash.ToLowerInvariant()
foreach ($z in @($FullZip, $CoreZip)) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($z)
    try {
        $entry = $zip.Entries | Where-Object { $_.FullName -eq "AiTeammate.dll" }
        if (-not $entry) { throw "Verify error: AiTeammate.dll missing from $z" }
        $s = $entry.Open()
        $sha = [System.Security.Cryptography.SHA256]::Create()
        $zipSha = ([BitConverter]::ToString($sha.ComputeHash($s)) -replace '-', '').ToLowerInvariant()
        $s.Close(); $sha.Dispose()
        if ($zipSha -ne $RepoDllSha) {
            throw "Verify error: AiTeammate.dll SHA mismatch in $z (zip=$zipSha repo=$RepoDllSha)"
        }
        Write-Host ("  [OK] {0}: AiTeammate.dll sha256={1}" -f (Split-Path -Leaf $z), $zipSha) -ForegroundColor DarkGreen
    } finally { $zip.Dispose() }
}

# ---------------------------------------------------------------- report
foreach ($st in @($FullStage, $CoreStage)) {
    Write-Host "`n--- staged files: $(Split-Path -Leaf $st) ---" -ForegroundColor Yellow
    Get-ChildItem -Path $st -File | Sort-Object Name | ForEach-Object {
        Write-Host ("  {0,-42} {1,12:N0} B" -f $_.Name, $_.Length)
    }
}

Remove-Item -Path $FullStage -Recurse -Force
Remove-Item -Path $CoreStage -Recurse -Force

Write-Host "`n[RELEASE] Packaged AiTeammate v$Version successfully:" -ForegroundColor Green
foreach ($z in @($FullZip, $CoreZip)) {
    $fi = Get-Item $z
    $sha = (Get-FileHash -Path $z -Algorithm SHA256).Hash.ToLowerInvariant()
    $mb = [math]::Round($fi.Length / 1MB, 2)
    Write-Host ("  - {0} | {1} MB | sha256={2}" -f $fi.Name, $mb, $sha) -ForegroundColor Cyan
}
