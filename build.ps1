# AiTeammate PowerShell Build Script
[CmdletBinding()]
param(
    [string]$Sts2Root = $env:STS2_ROOT
)

if (-not $Sts2Root) {
    $Sts2Root = "F:\SteamLibrary\steamapps\common\Slay the Spire 2"
}

$RepoRoot = $PSScriptRoot
$SrcMod = Join-Path $RepoRoot "src\AiTeammateMod.cs"
$SrcTurnCoordinator = Join-Path $RepoRoot "src\TurnCoordinator.cs"
$SrcFlowRoom = Join-Path $RepoRoot "src\FlowAndRoomPatches.cs"
$SrcUiOverlays = Join-Path $RepoRoot "src\AiTeammateUiOverlays.cs"
$SrcFlow = Join-Path $RepoRoot "src\RewardBackendFlow.cs"
$SrcTrace = Join-Path $RepoRoot "src\BattleTraceRecorder.cs"
$SrcEngine = Join-Path $RepoRoot "src\P2DecisionEngine.cs"
$SrcProbe = Join-Path $RepoRoot "src\DualSimKernelProbe.cs"
$SrcEnv = Join-Path $RepoRoot "src\DualCombatEnv.cs"
$SrcValidator = Join-Path $RepoRoot "src\TraceReplayValidator.cs"
$SrcWorker = Join-Path $RepoRoot "src\SimWorkerServer.cs"
$SrcLocalDuo = Join-Path $RepoRoot "src\LocalDuoHost.cs"
$SrcHybridHost = Join-Path $RepoRoot "src\HybridMultiplayerHostBridge.cs"
$SrcBotCustomNames = Join-Path $RepoRoot "src\BotCustomNameStore.cs"
$SrcAdapter = Join-Path $RepoRoot "src\CombatSolver2PAdapter.cs"
$SrcRelicSem = Join-Path $RepoRoot "src\RelicSemantics.cs"
$SrcRelicData = Join-Path $RepoRoot "src\RelicSemanticsData.cs"
$SrcStatusSem = Join-Path $RepoRoot "src\StatusCardSemantics.cs"
$SrcPowerRegistry = Join-Path $RepoRoot "src\PowerImpactRegistry.cs"
$SrcPowerFull = Join-Path $RepoRoot "src\PowerFullRegistry.cs"
$SrcPotionFull = Join-Path $RepoRoot "src\PotionFullRegistry.cs"
$SrcCard717 = Join-Path $RepoRoot "src\Card717AuditSemantics.cs"
$SrcQuestSem = Join-Path $RepoRoot "src\QuestSemantics.cs"
$SrcRestPatch = Join-Path $RepoRoot "src\RestSiteOptionPatches.cs"
$SrcAfflictionSem = Join-Path $RepoRoot "src\AfflictionSemantics.cs"
$SrcSpecialCardSem = Join-Path $RepoRoot "src\SpecialCardSemantics.cs"
$SrcEventSem = Join-Path $RepoRoot "src\EventSemantics.cs"
$SrcEventEval = Join-Path $RepoRoot "src\EventSemanticsEvaluator.cs"
$SrcEventExtract = Join-Path $RepoRoot "src\EventRuntimeExtractor.cs"
$SrcUpgradeDiff = Join-Path $RepoRoot "src\CardUpgradeDiffEvaluator.cs"
$SrcObserver = Join-Path $RepoRoot "src\ObserverMode.cs"
$SrcAct2Hive = Join-Path $RepoRoot "src\Act2HiveSemantics.cs"
$SrcAct3Glory = Join-Path $RepoRoot "src\Act3GlorySemantics.cs"
$SrcAct1 = Join-Path $RepoRoot "src\Act1Semantics.cs"
$SrcDread = Join-Path $RepoRoot "src\DreadAndModifierSemantics.cs"
$SrcMetaScaling = Join-Path $RepoRoot "src\MetaScalingCardPolicy.cs"
$SrcHeadless = Join-Path $RepoRoot "src\HeadlessClimbRuntime.cs"
$SrcWatchdog5262 = Join-Path $RepoRoot "src\ReloadGenerationWatchdog5_262.cs"
$SrcHumanFirstGate = Join-Path $RepoRoot "src\HumanFirstTurnGate.cs"
$SrcCardBlacklistWatchdog = Join-Path $RepoRoot "src\CombatCardBlacklistAndWatchdog.cs"
$SrcModCompatGuard = Join-Path $RepoRoot "src\ModCompatModalAndVoteGuard.cs"
$SrcHextechCompat = Join-Path $RepoRoot "src\HextechCompatBridge.cs"
$SrcModTextScorer = Join-Path $RepoRoot "src\ModAdaptive\ModTextSemanticScorer.cs"
$SrcModProbe = Join-Path $RepoRoot "src\ModAdaptive\CombatModCardProbe.cs"
$SrcModLedger = Join-Path $RepoRoot "src\ModAdaptive\ModAdaptiveLedger.cs"
$SrcP1EmergencyRescue = Join-Path $RepoRoot "src\P1EmergencyPotionRescue.cs"
$SrcManualBotPotion = Join-Path $RepoRoot "src\ManualBotPotionCommand5_330.cs"
$SrcLocalSl5266 = Join-Path $RepoRoot "src\LocalRoomRestartSlController.cs"
$SrcBugReportBundler = Join-Path $RepoRoot "src\BugReportBundler.cs"
$SrcWorkerIsolation = Join-Path $RepoRoot "src\WorkerIsolation5_231.cs"
$SrcStability = Join-Path $RepoRoot "src\StabilityPolicies5_188.cs"
$SrcAct1Strategy = Join-Path $RepoRoot "src\Act1Strategy5_189.cs"
$SrcPotionRoom = Join-Path $RepoRoot "src\PotionRoomPolicy5_190.cs"
$SrcNecroSem = Join-Path $RepoRoot "src\NecrobinderSemantics5_190.cs"
$SrcPostCombat = Join-Path $RepoRoot "src\PostCombatStallPolicy5_190.cs"
$SrcHeadlessFlags = Join-Path $RepoRoot "src\HeadlessAutoFlags5_191.cs"
$SrcOstySequence = Join-Path $RepoRoot "src\OstySequencePolicy5_191.cs"
$SrcPotionDedup = Join-Path $RepoRoot "src\PotionLogDedup5_191.cs"
$SrcAct2Tactics = Join-Path $RepoRoot "src\Act2Tactics5_192.cs"
$SrcDeckDiet = Join-Path $RepoRoot "src\DeckDietPolicy5_192.cs"
$SrcNnue = Join-Path $RepoRoot "src\CombatNnueEvaluator5_193.cs"
$SrcDeepSets = Join-Path $RepoRoot "src\DeckDeepSetsEvaluator5_195.cs"
$SrcMacroDeepSets5198 = Join-Path $RepoRoot "src\MacroDeepSets5_198.cs"
$SrcFoolSem5196 = Join-Path $RepoRoot "src\FoolSemantics5_196.cs"
$SrcSilentDraft5197 = Join-Path $RepoRoot "src\SilentDraftPolicy5_197.cs"
$SrcFoolDraft5199 = Join-Path $RepoRoot "src\FoolDraftPolicy5_199.cs"
$SrcAct2Boss5200 = Join-Path $RepoRoot "src\Act2BossTactics5_200.cs"
$SrcAct2Snap5200 = Join-Path $RepoRoot "src\Act2Snapshot5_200.cs"
$SrcAct1BossSnap5228 = Join-Path $RepoRoot "src\Act1BossSnapshot5_228.cs"
$SrcAct2BossSnap5233 = Join-Path $RepoRoot "src\Act2BossSnapshot5_233.cs"
$SrcAct3Snap5233 = Join-Path $RepoRoot "src\Act3Snapshot5_233.cs"
$SrcAct2Elite5204 = Join-Path $RepoRoot "src\Act2EliteTactics5_204.cs"
$SrcCoopSyn5205 = Join-Path $RepoRoot "src\CoopTurnSynergy5_205.cs"
$SrcCoopSched5232 = Join-Path $RepoRoot "src\CoopPhaseScheduler5_232.cs"
$SrcCoopBlackboard5320 = Join-Path $RepoRoot "src\CoopIntentBlackboard5_320.cs"
$SrcCrossTurn5325 = Join-Path $RepoRoot "src\CrossTurnBossPredictor5_325.cs"
$SrcScaleHorizon5205 = Join-Path $RepoRoot "src\ScalingHorizonPolicy5_205.cs"
$SrcObsMacro5207 = Join-Path $RepoRoot "src\ObserverMacroRecorder5_207.cs"
$SrcCrossAttn5208 = Join-Path $RepoRoot "src\CrossAttnDraftEvaluator5_208.cs"
$SrcCombatCrossAttn5226 = Join-Path $RepoRoot "src\CombatCrossAttnReranker5_226.cs"
$SrcPostSimFeat5313 = Join-Path $RepoRoot "src\PostSimCandidateFeatures5_313.cs"
$SrcPairwise5315 = Join-Path $RepoRoot "src\PairwiseReranker5_315.cs"
$SrcLocalSquad5209 = Join-Path $RepoRoot "src\LocalSquadManager5_209.cs"
$SrcOrtBootstrap = Join-Path $RepoRoot "src\AlphaDefect\OrtNativeBootstrap.cs"
$SrcAdSession = Join-Path $RepoRoot "src\AlphaDefect\AlphaDefectSessionManager.cs"
$SrcAdContentExtractor = Join-Path $RepoRoot "src\AlphaDefect\AlphaDefectContentExtractor.cs"
$SrcAdObs = Join-Path $RepoRoot "src\AlphaDefect\AlphaDefectMacroObs.cs"
$SrcAdEngine = Join-Path $RepoRoot "src\AlphaDefect\AlphaDefectMacroEngine.cs"
$SrcPerfDiag = Join-Path $RepoRoot "src\PerfDiagTracker.cs"
$SrcCoopSampleExp60 = Join-Path $RepoRoot "src\CoopValueSampleExporter6_0.cs"
$OrtLibDir = Join-Path $RepoRoot "lib\onnxruntime"
$OrtManagedDll = Join-Path $OrtLibDir "Microsoft.ML.OnnxRuntime.dll"
$OutDll = Join-Path $RepoRoot "mod\AiTeammate.dll"
$DataDir = Join-Path $Sts2Root "data_sts2_windows_x86_64"
$CscPath = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

Write-Host "==========================================" -ForegroundColor Cyan
Write-Host "Building AiTeammate.dll" -ForegroundColor Cyan
Write-Host "Repo Root: $RepoRoot"
Write-Host "StS2 Root: $Sts2Root"
Write-Host "Output:    $OutDll"
Write-Host "==========================================" -ForegroundColor Cyan

if (-not (Test-Path $DataDir)) {
    Write-Error "Could not find Slay the Spire 2 data directory at: $DataDir. Please set STS2_ROOT environment variable."
    exit 1
}

$RefFiles = @(
    "mscorlib.dll",
    "netstandard.dll",
    "System.Private.CoreLib.dll",
    "System.Runtime.dll",
    "System.Runtime.Loader.dll",
    "System.Collections.dll",
    "System.Collections.Concurrent.dll",
    "System.Memory.dll",
    "System.Text.Json.dll",
    "System.Console.dll",
    "System.Linq.dll",
    "System.Linq.Expressions.dll",
    "System.Threading.Tasks.dll",
    "System.Threading.dll",
    "System.Text.RegularExpressions.dll",
    "System.Reflection.Primitives.dll",
    "System.Reflection.Emit.ILGeneration.dll",
    "System.Reflection.Emit.Lightweight.dll",
    "System.Reflection.Emit.dll",
    "System.Runtime.InteropServices.dll",
    "System.Private.Uri.dll",
    "System.Net.Http.dll",
    "System.Net.Sockets.dll",
    "System.Net.Primitives.dll",
    "Microsoft.Win32.Primitives.dll",
    "System.ComponentModel.Primitives.dll",
    "System.Diagnostics.Process.dll",
    "System.IO.Compression.dll",
    "System.IO.Compression.FileSystem.dll",
    "GodotSharp.dll",
    "sts2.dll",
    "0Harmony.dll"
)

$ArgsList = @(
    "/nostdlib",
    "/noconfig",
    "/target:library",
    "/nowarn:1685,1701,1702",
    "/utf8output",
    "/codepage:65001",
    "/out:$OutDll"
)

foreach ($ref in $RefFiles) {
    $p = Join-Path $DataDir $ref
    if (Test-Path $p) {
        $ArgsList += "/r:$p"
    } else {
        Write-Warning "Reference missing: $p"
    }
}

$ArgsList += $SrcMod
$ArgsList += $SrcTurnCoordinator
$ArgsList += $SrcFlowRoom
$ArgsList += $SrcUiOverlays
$ArgsList += $SrcFlow
$ArgsList += $SrcTrace
$ArgsList += $SrcEngine
$ArgsList += $SrcProbe
$ArgsList += $SrcEnv
$ArgsList += $SrcValidator
$ArgsList += $SrcWorker
$ArgsList += $SrcLocalDuo
$ArgsList += $SrcHybridHost
$ArgsList += $SrcBotCustomNames
$ArgsList += $SrcAdapter
$ArgsList += $SrcRelicSem
$ArgsList += $SrcRelicData
$ArgsList += $SrcStatusSem
$ArgsList += $SrcPowerRegistry
$ArgsList += $SrcPowerFull
$ArgsList += $SrcPotionFull
$ArgsList += $SrcCard717
$ArgsList += $SrcQuestSem
$ArgsList += $SrcRestPatch
$ArgsList += $SrcAfflictionSem
$ArgsList += $SrcSpecialCardSem
$ArgsList += $SrcEventSem
$ArgsList += $SrcEventEval
$ArgsList += $SrcEventExtract
$ArgsList += $SrcUpgradeDiff
$ArgsList += $SrcObserver
$ArgsList += $SrcAct2Hive
$ArgsList += $SrcAct3Glory
$ArgsList += $SrcAct1
$ArgsList += $SrcDread
$ArgsList += $SrcMetaScaling
$ArgsList += $SrcHeadless
$ArgsList += $SrcWatchdog5262
$ArgsList += $SrcHumanFirstGate
$ArgsList += $SrcCardBlacklistWatchdog
$ArgsList += $SrcModCompatGuard
$ArgsList += $SrcHextechCompat
$ArgsList += $SrcModTextScorer
$ArgsList += $SrcModProbe
$ArgsList += $SrcModLedger
$ArgsList += $SrcP1EmergencyRescue
$ArgsList += $SrcManualBotPotion
$ArgsList += $SrcLocalSl5266
$ArgsList += $SrcBugReportBundler
$ArgsList += $SrcWorkerIsolation
$ArgsList += $SrcStability
$ArgsList += $SrcAct1Strategy
$ArgsList += $SrcPotionRoom
$ArgsList += $SrcNecroSem
$ArgsList += $SrcPostCombat
$ArgsList += $SrcHeadlessFlags
$ArgsList += $SrcOstySequence
$ArgsList += $SrcPotionDedup
$ArgsList += $SrcAct2Tactics
$ArgsList += $SrcDeckDiet
$ArgsList += $SrcNnue
$ArgsList += $SrcDeepSets
$ArgsList += $SrcMacroDeepSets5198
$ArgsList += $SrcFoolDraft5199
$ArgsList += $SrcAct2Boss5200
$ArgsList += $SrcAct2Snap5200
$ArgsList += $SrcAct1BossSnap5228
$ArgsList += $SrcAct2BossSnap5233
$ArgsList += $SrcAct3Snap5233
$ArgsList += $SrcAct2Elite5204
$ArgsList += $SrcCoopSyn5205
$ArgsList += $SrcCoopSched5232
$ArgsList += $SrcCoopBlackboard5320
$ArgsList += $SrcCrossTurn5325
$ArgsList += $SrcScaleHorizon5205
$ArgsList += $SrcObsMacro5207
$ArgsList += $SrcCrossAttn5208
$ArgsList += $SrcCombatCrossAttn5226
$ArgsList += $SrcPostSimFeat5313
$ArgsList += $SrcPairwise5315
$ArgsList += $SrcLocalSquad5209
$ArgsList += $SrcFoolSem5196
$ArgsList += $SrcSilentDraft5197
$ArgsList += $SrcOrtBootstrap
$ArgsList += $SrcAdSession
$ArgsList += $SrcAdContentExtractor
$ArgsList += $SrcAdObs
$ArgsList += $SrcAdEngine
$ArgsList += $SrcPerfDiag
$ArgsList += $SrcCoopSampleExp60

if (Test-Path $OrtManagedDll) {
    $ArgsList += "/r:$OrtManagedDll"
} else {
    Write-Error "Missing Microsoft.ML.OnnxRuntime.dll at: $OrtManagedDll"
    exit 1
}

& $CscPath $ArgsList
if ($LASTEXITCODE -eq 0) {
    Write-Host "[SUCCESS] Compilation successful -> $OutDll" -ForegroundColor Green
    $ModDir = Join-Path $RepoRoot "mod"
    foreach ($ortFile in @("Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll")) {
        $ortSrc = Join-Path $OrtLibDir $ortFile
        if (Test-Path $ortSrc) {
            Copy-Item -Path $ortSrc -Destination (Join-Path $ModDir $ortFile) -Force
        }
    }
    $ModSyncTargets = New-Object System.Collections.Generic.List[string]
    $DefaultModInstallDir = Join-Path $Sts2Root "mods\AiTeammate"
    if (Test-Path $DefaultModInstallDir) { [void]$ModSyncTargets.Add($DefaultModInstallDir) }
    $ModsParentDir = Join-Path $Sts2Root "mods"
    if (Test-Path $ModsParentDir) {
        foreach ($d in (Get-ChildItem -Path $ModsParentDir -Directory -Filter "AiTeammate*" -ErrorAction SilentlyContinue)) {
            if (-not $ModSyncTargets.Contains($d.FullName)) {
                [void]$ModSyncTargets.Add($d.FullName)
            }
        }
    }
    foreach ($ModInstallDir in $ModSyncTargets) {
        Copy-Item -Path $OutDll -Destination (Join-Path $ModInstallDir "AiTeammate.dll") -Force
        Write-Host "  -> Synced to: $ModInstallDir\AiTeammate.dll" -ForegroundColor DarkGreen
        # #5.176: sync manifest + settings so affects_gameplay=false / observer flags deploy too.
        foreach ($jsonName in @("AiTeammate.json", "aiteammate_settings.json")) {
            $jsonSrc = Join-Path (Join-Path $RepoRoot "mod") $jsonName
            if (Test-Path $jsonSrc) {
                Copy-Item -Path $jsonSrc -Destination (Join-Path $ModInstallDir $jsonName) -Force
                Write-Host "  -> Synced to: $ModInstallDir\$jsonName" -ForegroundColor DarkGreen
            }
        }
        foreach ($ortFile in @("Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll")) {
            $ortSrc = Join-Path $OrtLibDir $ortFile
            if (Test-Path $ortSrc) {
                Copy-Item -Path $ortSrc -Destination (Join-Path $ModInstallDir $ortFile) -Force
                Write-Host "  -> Synced to: $ModInstallDir\$ortFile" -ForegroundColor DarkGreen
            }
        }
        $AdDir = Join-Path $RepoRoot "ml\alphadefect"
        # Clean up legacy FP32 baked ONNX copies if present in ModInstallDir
        # Never call Remove-Item with an empty pipeline: on PowerShell 5.1 an empty
        # Get-ChildItem result raises "Remove-Item: missing path operand" and aborts the
        # rest of the sync (scratch\bin would silently keep a stale AiTeammate.dll).
        $staleFp32 = Get-ChildItem -Path $ModInstallDir -Filter "macro_*_fp32.onnx" -ErrorAction SilentlyContinue
        if ($staleFp32) {
            $staleFp32 | Remove-Item -Force -ErrorAction SilentlyContinue
        }
        $AdAssets = @(
            "macro_defect_v19_fp16.onnx", "vocab_defect_v19.json", "macro_defect_v19_meta.json",
            "macro_regent_v20_fp16.onnx", "vocab_regent_v20.json", "macro_regent_v20_meta.json",
            "macro_silent_v23_fp16.onnx", "vocab_silent_v23.json", "macro_silent_v23_meta.json",
            "macro_fool_v27_fp16.onnx", "vocab_fool_v27.json", "macro_fool_v27_meta.json",
            "macro_ironclad_v28_fp16.onnx", "vocab_ironclad_v28.json", "macro_ironclad_v28_meta.json",
            "macro_necrobinder_v28_fp16.onnx", "vocab_necrobinder_v28.json", "macro_necrobinder_v28_meta.json"
        )
        foreach ($adAsset in $AdAssets) {
            $adSrc = Join-Path $AdDir $adAsset
            if (Test-Path $adSrc) {
                Copy-Item -Path $adSrc -Destination (Join-Path $ModInstallDir $adAsset) -Force
                Write-Host "  -> Synced to: $ModInstallDir\$adAsset" -ForegroundColor DarkGreen
            }
        }
        foreach ($licFile in @("LICENSE", "THIRD_PARTY_LICENSES.txt")) {
            $licSrc = Join-Path $RepoRoot $licFile
            if (Test-Path $licSrc) {
                Copy-Item -Path $licSrc -Destination (Join-Path $ModInstallDir $licFile) -Force
                Write-Host "  -> Synced to: $ModInstallDir\$licFile" -ForegroundColor DarkGreen
            }
        }
    }
    $ScratchBin = Join-Path $RepoRoot "scratch\bin"
    if (Test-Path $ScratchBin) {
        Copy-Item -Path $OutDll -Destination (Join-Path $ScratchBin "AiTeammate.dll") -Force
        Write-Host "  -> Synced to: $ScratchBin\AiTeammate.dll" -ForegroundColor DarkGreen
        foreach ($ortFile in @("Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll")) {
            $ortSrc = Join-Path $OrtLibDir $ortFile
            if (Test-Path $ortSrc) {
                Copy-Item -Path $ortSrc -Destination (Join-Path $ScratchBin $ortFile) -Force
            }
        }
        $AdDir = Join-Path $RepoRoot "ml\alphadefect"
        foreach ($adAsset in $AdAssets) {
            $adSrc = Join-Path $AdDir $adAsset
            if (Test-Path $adSrc) {
                Copy-Item -Path $adSrc -Destination (Join-Path $ScratchBin $adAsset) -Force
            }
        }
    }
} else {
    Write-Error "[FAIL] Compilation failed with exit code $LASTEXITCODE"
    exit $LASTEXITCODE
}
