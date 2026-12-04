param(
    [int]$Instances = 1,
    [switch]$Fast = $true,
    [switch]$PureNative = $true,
    [double]$TimeScale = 3.0,
    [string]$Resolution = "960x540",
    [string]$P1Char = "",
    [string]$P2Char = ""
)

if ($Instances -lt 1) { $Instances = 1 }
if ($Instances -gt 2) {
    Write-Warning "Recommended max instances for 16GB RAM is 2; clamping Instances=$Instances -> 2."
    $Instances = 2
}

$exe = "F:\SteamLibrary\steamapps\common\Slay the Spire 2\SlayTheSpire2.exe"
if (-not (Test-Path $exe)) {
    Write-Error "SlayTheSpire2.exe not found at $exe"
    exit 1
}

$env:SteamAppId = "2868840"
$env:SteamGameId = "2868840"
$env:AITEAMMATE_AUTO_TEST_DUO = "1"
$env:AITEAMMATE_DUAL_AI_CLIMB = "1"
$env:AITEAMMATE_DUAL_AI_AUTOCLIMB = "1"
if ($Fast) {
    $env:AITEAMMATE_FAST_CLIMB = "1"
} else {
    Remove-Item Env:AITEAMMATE_FAST_CLIMB -ErrorAction SilentlyContinue
}
if ($PureNative) {
    $env:AITEAMMATE_PURE_NATIVE = "1"
} else {
    Remove-Item Env:AITEAMMATE_PURE_NATIVE -ErrorAction SilentlyContinue
}
$env:AITEAMMATE_TIMESCALE = "$TimeScale"
if (-not [string]::IsNullOrWhiteSpace($P1Char)) {
    $env:AITEAMMATE_P1_CHAR = $P1Char.Trim()
} else {
    Remove-Item Env:AITEAMMATE_P1_CHAR -ErrorAction SilentlyContinue
}
if (-not [string]::IsNullOrWhiteSpace($P2Char)) {
    $env:AITEAMMATE_P2_CHAR = $P2Char.Trim()
} else {
    Remove-Item Env:AITEAMMATE_P2_CHAR -ErrorAction SilentlyContinue
}

for ($i = 0; $i -lt $Instances; $i++) {
    $posX = 40 + ($i * 60)
    $posY = 40 + ($i * 40)
    $args = @("--windowed", "--resolution", $Resolution, "--position", "$posX,$posY")
    Write-Host "[start_background_climb] Launching instance #$($i + 1): $exe $($args -join ' ')"
    Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe -Parent) -ArgumentList $args | Out-Null
    if ($i -lt ($Instances - 1)) {
        Start-Sleep -Seconds 4
    }
}

Write-Host "[start_background_climb] Launched $Instances instance(s) (Fast=$($Fast.IsPresent), PureNative=$($PureNative.IsPresent), TimeScale=$TimeScale, Resolution=$Resolution)."
Write-Host "TIP: Do NOT minimize the game window to the taskbar (Godot pauses frame ticks when minimized). Use Alt+Tab and cover it with other windows instead."
