# AiTeammate v2.0.0 Release Packaging Script
# Produces dist\AiTeammate-v2.0.0.zip ready to extract directly into mods\AiTeammate\.
[CmdletBinding()]
param(
    [string]$Version = "2.0.0",
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $RepoRoot "dist" }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

$ModDir = Join-Path $RepoRoot "mod"
$OrtDir = Join-Path $RepoRoot "lib\onnxruntime"
$AdDir  = Join-Path $RepoRoot "ml\alphadefect"
$SpireNetDir = Join-Path $ModDir "spirenet"

$StageDir = Join-Path $OutDir "_stage_v$Version"
if (Test-Path $StageDir) { Remove-Item -Path $StageDir -Recurse -Force }
New-Item -ItemType Directory -Path $StageDir -Force | Out-Null

$CoreModFiles = @(
    "AiTeammate.dll",
    "AiTeammate.json",
    "aiteammate_settings.json",
    "card_scores.json",
    "combat_cross_attn_weights.json",
    "cross_attn_draft_weights.json",
    "deepsets_draft_weights.json",
    "nnue_value_weights.json"
)
$SpireNetAssets = @("net-1.bin", "net-2.bin", "net-3.bin", "names.txt", "side.bin", "points.txt")
$OrtFiles = @("Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll")
$AdAssets = @(
    "vocab_defect_v19.json", "macro_defect_v19_meta.json", "macro_defect_v19_fp16.onnx",
    "vocab_regent_v20.json", "macro_regent_v20_meta.json", "macro_regent_v20_fp16.onnx",
    "vocab_silent_v23.json", "macro_silent_v23_meta.json", "macro_silent_v23_fp16.onnx",
    "vocab_fool_v27.json", "macro_fool_v27_meta.json", "macro_fool_v27_fp16.onnx",
    "vocab_ironclad_v28.json", "macro_ironclad_v28_meta.json", "macro_ironclad_v28_fp16.onnx",
    "vocab_necrobinder_v28.json", "macro_necrobinder_v28_meta.json", "macro_necrobinder_v28_fp16.onnx"
)
$DocFiles = @("LICENSE", "THIRD_PARTY_NOTICES.md", "THIRD_PARTY.md", "THIRD_PARTY_LICENSES.txt", "README.md")

function Copy-Required([string]$src, [string]$dstDir, [string]$label) {
    if (-not (Test-Path -LiteralPath $src)) { throw "Missing required $label : $src (run .\build.ps1 first)" }
    Copy-Item -LiteralPath $src -Destination (Join-Path $dstDir (Split-Path -Leaf $src)) -Force
}

foreach ($f in $CoreModFiles) { Copy-Required (Join-Path $ModDir $f) $StageDir "core mod file" }
foreach ($f in $OrtFiles) {
    $p = Join-Path $OrtDir $f
    if (-not (Test-Path -LiteralPath $p)) { $p = Join-Path $ModDir $f }
    Copy-Required $p $StageDir "ONNX Runtime file"
}
foreach ($f in $AdAssets) { Copy-Required (Join-Path $AdDir $f) $StageDir "legacy AlphaDefect asset" }
foreach ($f in $DocFiles) { Copy-Required (Join-Path $RepoRoot $f) $StageDir "doc/license file" }

$StageSpireNetDir = Join-Path $StageDir "spirenet"
New-Item -ItemType Directory -Path $StageSpireNetDir -Force | Out-Null
foreach ($f in $SpireNetAssets) {
    Copy-Required (Join-Path $SpireNetDir $f) $StageSpireNetDir "SpireNet asset"
}

# Compliance checks: forbid debug artifacts, logs, personal profiles, or game DLLs
$ForbiddenPatterns = @(
    "*.pdb", "*.log", "*.zip", "*.py", "*.ps1", "*.cs", "*.exe", "*.dmp", "*.bak", "*.save",
    "mod_learned_profile.json", "learned_values.json", "*catalog*.json",
    "sts2.dll", "SpireStrategist.dll", "CombatSolver.dll", "STS2-RitsuLib.dll", "0Harmony.dll"
)
foreach ($pat in $ForbiddenPatterns) {
    $hits = Get-ChildItem -Path $StageDir -Recurse -Filter $pat -ErrorAction SilentlyContinue
    if ($hits) { throw "Compliance error: forbidden file '$pat' in stage -> $($hits.FullName -join ', ')" }
}

$OutZip = Join-Path $OutDir "AiTeammate-v$Version.zip"
if (Test-Path -LiteralPath $OutZip) { Remove-Item -LiteralPath $OutZip -Force }

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($StageDir, $OutZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

# Verify DLL SHA-256 inside zip == mod\AiTeammate.dll
$RepoDllSha = (Get-FileHash -LiteralPath (Join-Path $ModDir "AiTeammate.dll") -Algorithm SHA256).Hash
$zip = [System.IO.Compression.ZipFile]::OpenRead($OutZip)
try {
    $entry = $zip.Entries | Where-Object { $_.FullName -eq "AiTeammate.dll" }
    if (-not $entry) { throw "Verify error: AiTeammate.dll missing from $OutZip" }
    $s = $entry.Open()
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $zipSha = ([BitConverter]::ToString($sha.ComputeHash($s)) -replace '-', '')
    $s.Close(); $sha.Dispose()
    if ($zipSha -ne $RepoDllSha) {
        throw "Verify error: AiTeammate.dll SHA mismatch (zip=$zipSha repo=$RepoDllSha)"
    }
    Write-Host "[OK] Packaged $OutZip ($((Get-Item -LiteralPath $OutZip).Length) bytes)" -ForegroundColor Green
    Write-Host "[OK] Zip AiTeammate.dll SHA-256 verified: $zipSha" -ForegroundColor Green
    Write-Host "`n--- Zip Entries ($($zip.Entries.Count)) ---" -ForegroundColor Cyan
    $zip.Entries | Sort-Object FullName | ForEach-Object {
        Write-Host ("  {0,-44} {1,12:N0} B" -f $_.FullName, $_.Length)
    }
} finally {
    $zip.Dispose()
}

Remove-Item -LiteralPath $StageDir -Recurse -Force
