# AiTeammate PowerShell Build Script (.NET 9 SDK)
[CmdletBinding()]
param(
    [string]$Sts2Root = $env:STS2_ROOT
)

$ErrorActionPreference = 'Stop'

if (-not $Sts2Root) {
    $Sts2Root = "F:\SteamLibrary\steamapps\common\Slay the Spire 2"
}

$RepoRoot = $PSScriptRoot
$CsprojPath = Join-Path $RepoRoot "AiTeammate.csproj"
$OrtLibDir = Join-Path $RepoRoot "lib\onnxruntime"
$OrtManagedDll = Join-Path $OrtLibDir "Microsoft.ML.OnnxRuntime.dll"
$OutDll = Join-Path $RepoRoot "mod\AiTeammate.dll"
$DataDir = Join-Path $Sts2Root "data_sts2_windows_x86_64"
$Sts2Ref = Join-Path $RepoRoot "scratch\refs\sts2.publicized.dll"

$DotnetExe = $env:DOTNET9_EXE
if (-not $DotnetExe -or -not (Test-Path -LiteralPath $DotnetExe)) {
    $PortableDotnet = "F:\dev\tools\dotnet9\dotnet.exe"
    if (Test-Path -LiteralPath $PortableDotnet) {
        $DotnetExe = $PortableDotnet
    } else {
        $DotnetExe = "dotnet"
    }
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"

Write-Host "==========================================" -ForegroundColor Cyan
Write-Host "Building AiTeammate.dll (.NET 9 SDK)" -ForegroundColor Cyan
Write-Host "Repo Root: $RepoRoot"
Write-Host "StS2 Root: $Sts2Root"
Write-Host "Dotnet:    $DotnetExe"
Write-Host "StS2 Ref:  $Sts2Ref"
Write-Host "Output:    $OutDll"
Write-Host "==========================================" -ForegroundColor Cyan

if (-not (Test-Path -LiteralPath $DataDir)) {
    Write-Error "Could not find Slay the Spire 2 data directory at: $DataDir. Please set STS2_ROOT environment variable."
    exit 1
}
if (-not (Test-Path -LiteralPath $Sts2Ref)) {
    Write-Error "Missing publicized sts2.dll at: $Sts2Ref. Run Publicizer first."
    exit 1
}
if (-not (Test-Path -LiteralPath $OrtManagedDll)) {
    Write-Error "Missing Microsoft.ML.OnnxRuntime.dll at: $OrtManagedDll"
    exit 1
}

& $DotnetExe build $CsprojPath -c Release "-p:Sts2Root=$Sts2Root" "-p:Sts2DataDir=$DataDir" "-p:Sts2Ref=$Sts2Ref" --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "[FAIL] Compilation failed with exit code $LASTEXITCODE"
    exit $LASTEXITCODE
}

$BuiltDll = Join-Path $RepoRoot "bin\Release\net9.0\AiTeammate.dll"
if (-not (Test-Path -LiteralPath $BuiltDll)) {
    Write-Error "[FAIL] Expected built assembly not found: $BuiltDll"
    exit 1
}

$ModDir = Join-Path $RepoRoot "mod"
New-Item -ItemType Directory -Force -Path $ModDir | Out-Null
Copy-Item -Path $BuiltDll -Destination $OutDll -Force
Write-Host "[SUCCESS] Compilation successful -> $OutDll" -ForegroundColor Green

$DistributedDlls = New-Object System.Collections.Generic.List[string]
[void]$DistributedDlls.Add($OutDll)

foreach ($ortFile in @("Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll")) {
    $ortSrc = Join-Path $OrtLibDir $ortFile
    if (Test-Path -LiteralPath $ortSrc) {
        Copy-Item -Path $ortSrc -Destination (Join-Path $ModDir $ortFile) -Force
    }
}

$AdDir = Join-Path $RepoRoot "ml\alphadefect"
$SpireNetSrcDir = if ($env:SPIRENET_WEIGHTS_DIR) { $env:SPIRENET_WEIGHTS_DIR } else { "F:\dev\ref\spire-coach\mod\SpireCoach" }
$SpireNetAssets = @("net-1.bin", "net-2.bin", "net-3.bin", "names.txt", "side.bin", "points.txt")
$ModSpireNetDir = Join-Path $ModDir "spirenet"
if (Test-Path -LiteralPath $SpireNetSrcDir) {
    New-Item -ItemType Directory -Force -Path $ModSpireNetDir | Out-Null
    foreach ($snAsset in $SpireNetAssets) {
        $snSrc = Join-Path $SpireNetSrcDir $snAsset
        if (Test-Path -LiteralPath $snSrc) {
            Copy-Item -Path $snSrc -Destination (Join-Path $ModSpireNetDir $snAsset) -Force
        }
    }
}
$AdAssets = @(
    "macro_defect_v19_fp16.onnx", "vocab_defect_v19.json", "macro_defect_v19_meta.json",
    "macro_regent_v20_fp16.onnx", "vocab_regent_v20.json", "macro_regent_v20_meta.json",
    "macro_silent_v23_fp16.onnx", "vocab_silent_v23.json", "macro_silent_v23_meta.json",
    "macro_fool_v27_fp16.onnx", "vocab_fool_v27.json", "macro_fool_v27_meta.json",
    "macro_ironclad_v28_fp16.onnx", "vocab_ironclad_v28.json", "macro_ironclad_v28_meta.json",
    "macro_necrobinder_v28_fp16.onnx", "vocab_necrobinder_v28.json", "macro_necrobinder_v28_meta.json"
)

$ModSyncTargets = New-Object System.Collections.Generic.List[string]
$DefaultModInstallDir = Join-Path $Sts2Root "mods\AiTeammate"
if (Test-Path -LiteralPath $DefaultModInstallDir) { [void]$ModSyncTargets.Add($DefaultModInstallDir) }
$ModsParentDir = Join-Path $Sts2Root "mods"
if (Test-Path -LiteralPath $ModsParentDir) {
    foreach ($d in (Get-ChildItem -Path $ModsParentDir -Directory -Filter "AiTeammate*" -ErrorAction SilentlyContinue)) {
        if (-not $ModSyncTargets.Contains($d.FullName)) {
            [void]$ModSyncTargets.Add($d.FullName)
        }
    }
}

foreach ($ModInstallDir in $ModSyncTargets) {
    $targetDll = Join-Path $ModInstallDir "AiTeammate.dll"
    Copy-Item -Path $OutDll -Destination $targetDll -Force
    [void]$DistributedDlls.Add($targetDll)
    Write-Host "  -> Synced to: $targetDll" -ForegroundColor DarkGreen
    foreach ($jsonName in @("AiTeammate.json", "aiteammate_settings.json")) {
        $jsonSrc = Join-Path $ModDir $jsonName
        if (Test-Path -LiteralPath $jsonSrc) {
            Copy-Item -Path $jsonSrc -Destination (Join-Path $ModInstallDir $jsonName) -Force
            Write-Host "  -> Synced to: $ModInstallDir\$jsonName" -ForegroundColor DarkGreen
        }
    }
    foreach ($ortFile in @("Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll")) {
        $ortSrc = Join-Path $OrtLibDir $ortFile
        if (Test-Path -LiteralPath $ortSrc) {
            Copy-Item -Path $ortSrc -Destination (Join-Path $ModInstallDir $ortFile) -Force
            Write-Host "  -> Synced to: $ModInstallDir\$ortFile" -ForegroundColor DarkGreen
        }
    }
    $staleFp32 = Get-ChildItem -Path $ModInstallDir -Filter "macro_*_fp32.onnx" -ErrorAction SilentlyContinue
    if ($staleFp32) {
        $staleFp32 | Remove-Item -Force -ErrorAction SilentlyContinue
    }
    foreach ($adAsset in $AdAssets) {
        $adSrc = Join-Path $AdDir $adAsset
        if (Test-Path -LiteralPath $adSrc) {
            Copy-Item -Path $adSrc -Destination (Join-Path $ModInstallDir $adAsset) -Force
            Write-Host "  -> Synced to: $ModInstallDir\$adAsset" -ForegroundColor DarkGreen
        }
    }
    if (Test-Path -LiteralPath $SpireNetSrcDir) {
        $targetSnDir = Join-Path $ModInstallDir "spirenet"
        New-Item -ItemType Directory -Force -Path $targetSnDir | Out-Null
        foreach ($snAsset in $SpireNetAssets) {
            $snSrc = Join-Path $SpireNetSrcDir $snAsset
            if (Test-Path -LiteralPath $snSrc) {
                Copy-Item -Path $snSrc -Destination (Join-Path $targetSnDir $snAsset) -Force
                Write-Host "  -> Synced to: $targetSnDir\$snAsset" -ForegroundColor DarkGreen
            }
        }
    }
    foreach ($licFile in @("LICENSE", "THIRD_PARTY_LICENSES.txt", "THIRD_PARTY_NOTICES.md")) {
        $licSrc = Join-Path $RepoRoot $licFile
        if (Test-Path -LiteralPath $licSrc) {
            Copy-Item -Path $licSrc -Destination (Join-Path $ModInstallDir $licFile) -Force
            Write-Host "  -> Synced to: $ModInstallDir\$licFile" -ForegroundColor DarkGreen
        }
    }
}

$ScratchBin = Join-Path $RepoRoot "scratch\bin"
New-Item -ItemType Directory -Force -Path $ScratchBin | Out-Null
$ScratchDll = Join-Path $ScratchBin "AiTeammate.dll"
Copy-Item -Path $OutDll -Destination $ScratchDll -Force
[void]$DistributedDlls.Add($ScratchDll)
Write-Host "  -> Synced to: $ScratchDll" -ForegroundColor DarkGreen
foreach ($ortFile in @("Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll")) {
    $ortSrc = Join-Path $OrtLibDir $ortFile
    if (Test-Path -LiteralPath $ortSrc) {
        Copy-Item -Path $ortSrc -Destination (Join-Path $ScratchBin $ortFile) -Force
    }
}
foreach ($adAsset in $AdAssets) {
    $adSrc = Join-Path $AdDir $adAsset
    if (Test-Path -LiteralPath $adSrc) {
        Copy-Item -Path $adSrc -Destination (Join-Path $ScratchBin $adAsset) -Force
    }
}
if (Test-Path -LiteralPath $SpireNetSrcDir) {
    $scratchSnDir = Join-Path $ScratchBin "spirenet"
    New-Item -ItemType Directory -Force -Path $scratchSnDir | Out-Null
    foreach ($snAsset in $SpireNetAssets) {
        $snSrc = Join-Path $SpireNetSrcDir $snAsset
        if (Test-Path -LiteralPath $snSrc) {
            Copy-Item -Path $snSrc -Destination (Join-Path $scratchSnDir $snAsset) -Force
        }
    }
}

Write-Host "------------------------------------------" -ForegroundColor Cyan
Write-Host "SHA-256 Consistency Check:" -ForegroundColor Cyan
$ExpectedHash = $null
foreach ($dllPath in $DistributedDlls) {
    $h = (Get-FileHash -LiteralPath $dllPath -Algorithm SHA256).Hash
    Write-Host "  $h  $dllPath"
    if ($null -eq $ExpectedHash) {
        $ExpectedHash = $h
    } elseif ($h -ne $ExpectedHash) {
        Write-Error "[FAIL] SHA-256 mismatch on $dllPath (expected $ExpectedHash, got $h)"
        exit 1
    }
}
Write-Host "[OK] All $($DistributedDlls.Count) AiTeammate.dll copies match SHA-256: $ExpectedHash" -ForegroundColor Green
