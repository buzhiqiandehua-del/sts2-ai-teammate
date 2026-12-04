# AiTeammate v1.0.0 Release Packaging Script
[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) {
    $OutDir = Join-Path $RepoRoot "dist"
}
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null

$ModDir = Join-Path $RepoRoot "mod"
$OrtDir = Join-Path $RepoRoot "lib\onnxruntime"
$AdDir = Join-Path $RepoRoot "ml\alphadefect"

$CoreStage = Join-Path $OutDir "_stage_core"
$WeightsStage = Join-Path $OutDir "_stage_weights"
foreach ($s in @($CoreStage, $WeightsStage)) {
    if (Test-Path $s) { Remove-Item -Path $s -Recurse -Force }
    New-Item -ItemType Directory -Path $s -Force | Out-Null
}

# 1. Stage Core Package
$CoreModFiles = @(
    "AiTeammate.dll",
    "AiTeammate.json",
    "aiteammate_settings.json",
    "combat_cross_attn_weights.json",
    "nnue_value_weights.json",
    "deepsets_draft_weights.json",
    "cross_attn_draft_weights.json"
)
foreach ($f in $CoreModFiles) {
    $src = Join-Path $ModDir $f
    if (-not (Test-Path $src)) {
        throw "Missing required core mod file: $src (run .\build.ps1 first)"
    }
    Copy-Item -Path $src -Destination (Join-Path $CoreStage $f) -Force
}

$OrtFiles = @(
    "Microsoft.ML.OnnxRuntime.dll",
    "onnxruntime.dll",
    "onnxruntime_providers_shared.dll"
)
foreach ($f in $OrtFiles) {
    $src = Join-Path $OrtDir $f
    if (-not (Test-Path $src)) { $src = Join-Path $ModDir $f }
    if (-not (Test-Path $src)) {
        throw "Missing required ONNX Runtime file: $f"
    }
    Copy-Item -Path $src -Destination (Join-Path $CoreStage $f) -Force
}

$AdCoreMetaFiles = @(
    "vocab_defect_v19.json", "macro_defect_v19_meta.json",
    "vocab_regent_v20.json", "macro_regent_v20_meta.json",
    "vocab_silent_v23.json", "macro_silent_v23_meta.json",
    "vocab_fool_v27.json", "macro_fool_v27_meta.json",
    "vocab_ironclad_v28.json", "macro_ironclad_v28_meta.json",
    "vocab_necrobinder_v28.json", "macro_necrobinder_v28_meta.json"
)
foreach ($f in $AdCoreMetaFiles) {
    $src = Join-Path $AdDir $f
    if (-not (Test-Path $src)) {
        throw "Missing required AlphaDefect vocab/meta file: $src"
    }
    Copy-Item -Path $src -Destination (Join-Path $CoreStage $f) -Force
}

foreach ($doc in @("LICENSE", "THIRD_PARTY_LICENSES.txt", "README.md")) {
    $src = Join-Path $RepoRoot $doc
    if (-not (Test-Path $src)) {
        throw "Missing required repo doc: $src"
    }
    Copy-Item -Path $src -Destination (Join-Path $CoreStage $doc) -Force
}

# 2. Stage Optional AlphaDefect FP16 Weights Package (zero baked_content / zero catalog.json)
$WeightFiles = @(
    "macro_defect_v19_fp16.onnx",
    "macro_regent_v20_fp16.onnx",
    "macro_silent_v23_fp16.onnx",
    "macro_fool_v27_fp16.onnx",
    "macro_ironclad_v28_fp16.onnx",
    "macro_necrobinder_v28_fp16.onnx"
)
foreach ($f in $WeightFiles) {
    $src = Join-Path $AdDir $f
    if (-not (Test-Path $src)) {
        throw "Missing required AlphaDefect clean ONNX file: $src"
    }
    Copy-Item -Path $src -Destination (Join-Path $WeightsStage $f) -Force
}
Copy-Item -Path (Join-Path $RepoRoot "THIRD_PARTY_LICENSES.txt") -Destination (Join-Path $WeightsStage "THIRD_PARTY_LICENSES.txt") -Force

# Safety check: verify zero forbidden assets in either staging folder
$ForbiddenPatterns = @("*catalog*.json", "sts2.dll", "SpireStrategist.dll", "CombatSolver.dll", "STS2-RitsuLib.dll", "0Harmony.dll")
foreach ($st in @($CoreStage, $WeightsStage)) {
    foreach ($pat in $ForbiddenPatterns) {
        $hits = Get-ChildItem -Path $st -Recurse -Filter $pat
        if ($hits) {
            throw "Compliance error: forbidden file matched '$pat' in $st"
        }
    }
}

$CoreZip = Join-Path $OutDir "AiTeammate-v$Version-core.zip"
$WeightsZip = Join-Path $OutDir "AiTeammate-v$Version-alphadefect-weights.zip"
foreach ($z in @($CoreZip, $WeightsZip)) {
    if (Test-Path $z) { Remove-Item -Path $z -Force }
}

Compress-Archive -Path (Join-Path $CoreStage "*") -DestinationPath $CoreZip -CompressionLevel Optimal
Compress-Archive -Path (Join-Path $WeightsStage "*") -DestinationPath $WeightsZip -CompressionLevel Optimal

Remove-Item -Path $CoreStage -Recurse -Force
Remove-Item -Path $WeightsStage -Recurse -Force

Write-Host "`n[RELEASE] Packaged AiTeammate v$Version successfully:" -ForegroundColor Green
foreach ($z in @($CoreZip, $WeightsZip)) {
    $fi = Get-Item $z
    $sha = (Get-FileHash -Path $z -Algorithm SHA256).Hash.ToLowerInvariant()
    $mb = [math]::Round($fi.Length / 1MB, 2)
    Write-Host ("  - {0} | {1} MB | sha256={2}" -f $fi.Name, $mb, $sha) -ForegroundColor Cyan
}
