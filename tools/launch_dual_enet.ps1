<#
.SYNOPSIS
    One-click local ENet hybrid multiplayer self-test launcher (1 modded Host + 1~2 vanilla --nomods Clients).
.EXAMPLE
    pwsh -ExecutionPolicy Bypass -File F:\dev\AiTeammate\tools\launch_dual_enet.ps1
.EXAMPLE
    pwsh -ExecutionPolicy Bypass -File F:\dev\AiTeammate\tools\launch_dual_enet.ps1 -Clients 2
.EXAMPLE
    pwsh -ExecutionPolicy Bypass -File F:\dev\AiTeammate\tools\launch_dual_enet.ps1 -Mode load
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 2)]
    [int]$Clients = 1,

    [ValidateSet("host_standard", "load", "host_custom")]
    [string]$Mode = "host_standard",

    [int]$HostPort = 33771,

    [string]$ExePath = "",

    [switch]$IsolateHostData,

    [switch]$NoWait,

    [switch]$KillExisting
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Resolve-Sts2Exe {
    param([string]$OverridePath)
    if ($OverridePath -and (Test-Path -LiteralPath $OverridePath)) {
        return (Resolve-Path -LiteralPath $OverridePath).Path
    }
    $candidates = @()
    if ($env:STS2_EXE) { $candidates += $env:STS2_EXE }
    if ($env:STS2_ROOT) { $candidates += (Join-Path $env:STS2_ROOT "SlayTheSpire2.exe") }
    $candidates += "F:\SteamLibrary\steamapps\common\Slay the Spire 2\SlayTheSpire2.exe"
    $candidates += "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\SlayTheSpire2.exe"
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath $c)) {
            return (Resolve-Path -LiteralPath $c).Path
        }
    }
    throw "Could not locate SlayTheSpire2.exe. Pass -ExePath <path> or set STS2_ROOT."
}

function Get-SplitWindowLayout {
    param([int]$ClientCount)
    $waX = 0; $waY = 0; $waW = 1920; $waH = 1040
    $gotScreen = $false
    try {
        Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
        $wa = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
        if ($wa.Width -ge 800 -and $wa.Height -ge 600) {
            $waX = $wa.X; $waY = $wa.Y; $waW = $wa.Width; $waH = $wa.Height
            $gotScreen = $true
        }
    }
    catch {
        $gotScreen = $false
    }

    if (-not $gotScreen) {
        $cRects = @()
        for ($i = 0; $i -lt $ClientCount; $i++) {
            $yOff = if ($ClientCount -gt 1) { 60 + $i * 280 } else { 60 }
            $hVal = if ($ClientCount -gt 1) { 270 } else { 540 }
            $cRects += [PSCustomObject]@{ X = 960; Y = $yOff; W = 920; H = $hVal }
        }
        return [PSCustomObject]@{
            Host    = [PSCustomObject]@{ X = 20; Y = 60; W = 920; H = 540 }
            Clients = $cRects
        }
    }

    $pad = 16
    $halfW = [Math]::Floor(($waW - $pad * 3) / 2)
    $hostH = [Math]::Floor(($waH - $pad * 2) * 0.85)
    $hostRect = [PSCustomObject]@{
        X = $waX + $pad
        Y = $waY + $pad
        W = $halfW
        H = $hostH
    }

    $clientRects = @()
    if ($ClientCount -eq 1) {
        $clientRects += [PSCustomObject]@{
            X = $waX + $pad * 2 + $halfW
            Y = $waY + $pad
            W = $halfW
            H = $hostH
        }
    }
    else {
        $eachH = [Math]::Floor(($waH - $pad * ($ClientCount + 1)) / $ClientCount)
        for ($i = 0; $i -lt $ClientCount; $i++) {
            $clientRects += [PSCustomObject]@{
                X = $waX + $pad * 2 + $halfW
                Y = $waY + $pad + $i * ($eachH + $pad)
                W = $halfW
                H = $eachH
            }
        }
    }

    return [PSCustomObject]@{
        Host    = $hostRect
        Clients = $clientRects
    }
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
$GameExe = Resolve-Sts2Exe -OverridePath $ExePath
$GameDir = Split-Path -Parent $GameExe

# 1. Check residual SlayTheSpire2 processes / port occupancy
$existing = @(Get-Process -Name "SlayTheSpire2" -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0) {
    if ($KillExisting) {
        Write-Host ("[ENetDual] Stopping " + $existing.Count + " existing SlayTheSpire2 process(es)...") -ForegroundColor Yellow
        $existing | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 1
    }
    else {
        Write-Warning ("Found " + $existing.Count + " running SlayTheSpire2 process(es) (PIDs: " + (($existing.Id) -join ", ") + "). Re-run with -KillExisting to clean them up and avoid UDP port " + $HostPort + " conflict.")
        exit 1
    }
}

# 2. Prepare isolated log & userdata directories
$Timestamp = Get-Date -Format "yyyyMMdd_HHmmss"
$LogDir = Join-Path $RepoRoot ("logs\enet_dual_" + $Timestamp)
New-Item -ItemType Directory -Path $LogDir -Force | Out-Null

$UserDataRoot = Join-Path $RepoRoot "scratch\enet_userdata"
New-Item -ItemType Directory -Path $UserDataRoot -Force | Out-Null

$HostLog = Join-Path $LogDir "host_enet.log"
$Layout = Get-SplitWindowLayout -ClientCount $Clients

# 3. Build Host arguments (with Mods enabled)
$HostArgs = @(
    "--force-steam=off",
    ("--fastmp=" + $Mode),
    ("--log-file=" + $HostLog),
    ("--resolution=" + $Layout.Host.W + "x" + $Layout.Host.H),
    ("--position=" + $Layout.Host.X + "," + $Layout.Host.Y)
)
if ($IsolateHostData) {
    $HostUserDir = Join-Path $UserDataRoot "host"
    New-Item -ItemType Directory -Path $HostUserDir -Force | Out-Null
    $HostArgs += ("--user-data-dir=" + $HostUserDir)
}

Write-Host "==========================================" -ForegroundColor Cyan
Write-Host "  ENet Hybrid Multiplayer Local Launcher" -ForegroundColor Cyan
Write-Host ("  Exe:      " + $GameExe)
Write-Host ("  Mode:     " + $Mode + " | Clients: " + $Clients + " | Port: " + $HostPort)
Write-Host ("  Logs:     " + $LogDir)
Write-Host "==========================================" -ForegroundColor Cyan

$LaunchedProcs = @()
$HostProc = Start-Process -FilePath $GameExe -WorkingDirectory $GameDir -ArgumentList $HostArgs -PassThru
$LaunchedProcs += $HostProc
Write-Host ("[ENetDual] Host started (PID=" + $HostProc.Id + "), waiting for UDP :" + $HostPort + " or lobby log...")

# 4. Deterministic wait for Host readiness (max 30s, 500ms poll)
$HostReady = $false
$MaxPolls = 60
for ($p = 0; $p -lt $MaxPolls; $p++) {
    if ($HostProc.HasExited) {
        Write-Error ("[ENetDual] Host exited prematurely (exit=" + $HostProc.ExitCode + "). Check log: " + $HostLog)
        exit 1
    }

    try {
        $udp = Get-NetUDPEndpoint -LocalPort $HostPort -ErrorAction SilentlyContinue
        if ($udp) {
            $HostReady = $true
            Write-Host ("[ENetDual] Detected UDP endpoint on port " + $HostPort + "!") -ForegroundColor Green
            break
        }
    }
    catch { }

    if (Test-Path -LiteralPath $HostLog) {
        try {
            $logChunk = Get-Content -LiteralPath $HostLog -Raw -ErrorAction SilentlyContinue
            if ($logChunk -and ($logChunk -match "ENetHost|StartHost|StartRunLobby|LoadRunLobby|33771|Listening")) {
                $HostReady = $true
                Write-Host "[ENetDual] Detected Host lobby/ENet readiness in host_enet.log!" -ForegroundColor Green
                break
            }
        }
        catch { }
    }

    Start-Sleep -Milliseconds 500
}

if (-not $HostReady) {
    Write-Error ("[ENetDual] Timed out (30s) waiting for Host ENet/Lobby readiness. Check log: " + $HostLog)
    exit 1
}

Start-Sleep -Seconds 1

# 5. Launch 1~2 vanilla --nomods Clients with isolated userdata & logs
$ClientLogPaths = @()
for ($ci = 1; $ci -le $Clients; $ci++) {
    $clientId = 999 + $ci
    $cLog = Join-Path $LogDir ("client" + $ci + "_enet.log")
    $ClientLogPaths += $cLog
    $cUserDir = Join-Path $UserDataRoot ("client" + $ci)
    New-Item -ItemType Directory -Path $cUserDir -Force | Out-Null

    $rect = $Layout.Clients[$ci - 1]
    $cArgs = @(
        "--force-steam=off",
        "--fastmp=join",
        ("--clientId=" + $clientId),
        "--nomods",
        ("--log-file=" + $cLog),
        ("--user-data-dir=" + $cUserDir),
        ("--resolution=" + $rect.W + "x" + $rect.H),
        ("--position=" + $rect.X + "," + $rect.Y)
    )
    $cProc = Start-Process -FilePath $GameExe -WorkingDirectory $GameDir -ArgumentList $cArgs -PassThru
    $LaunchedProcs += $cProc
    Write-Host ("[ENetDual] Client " + $ci + " (--nomods, clientId=" + $clientId + ") started (PID=" + $cProc.Id + ")")
    if ($ci -lt $Clients) {
        Start-Sleep -Milliseconds 600
    }
}

if ($NoWait) {
    Write-Host ("[ENetDual] -NoWait specified. Logs directory: " + $LogDir) -ForegroundColor Yellow
    exit 0
}

Write-Host "[ENetDual] Waiting for all game windows to close..." -ForegroundColor Cyan
foreach ($proc in $LaunchedProcs) {
    try {
        if (-not $proc.HasExited) {
            $proc.WaitForExit()
        }
    }
    catch { }
}

# 6. Post-run automatic log health summary
Write-Host ""
Write-Host "================ ENET DUAL LOG SUMMARY ================" -ForegroundColor Cyan
$AllLogs = @($HostLog) + $ClientLogPaths
foreach ($lp in $AllLogs) {
    $name = Split-Path -Leaf $lp
    Write-Host ("--- " + $name + " ---") -ForegroundColor Yellow
    if (-not (Test-Path -LiteralPath $lp)) {
        Write-Host "  (log file not created)"
        continue
    }
    $lines = @(Get-Content -LiteralPath $lp -ErrorAction SilentlyContinue)
    foreach ($pat in @("StateDivergence", "\[ERROR\]", "Exception")) {
        $hits = @($lines | Select-String -Pattern $pat)
        Write-Host ("  " + $pat + ": count=" + $hits.Count)
        $maxShow = [Math]::Min(5, $hits.Count)
        for ($k = 0; $k -lt $maxShow; $k++) {
            Write-Host ("    " + $hits[$k].Line)
        }
    }
    $diagHits = @($lines | Select-String -Pattern "HybridBlackScreenDiag|HybridLobbyWire|PlayerJoinedMessage|NRemoteLobbyPlayer")
    Write-Host ("  HybridDiag/LobbyWire hits: count=" + $diagHits.Count)
    $maxDiag = [Math]::Min(15, $diagHits.Count)
    for ($k = 0; $k -lt $maxDiag; $k++) {
        Write-Host ("    " + $diagHits[$k].Line)
    }
}
Write-Host "=======================================================" -ForegroundColor Cyan
Write-Host ("Full logs saved at: " + $LogDir) -ForegroundColor Green
