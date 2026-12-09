# run_swarm_opt_ab_bench.ps1
# Automated A/B mechanics & performance comparison benchmark for TABCoopMod's
# toggleable late-game swarm algorithmic optimization modules (M1..M6).
#
# Usage:
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_swarm_opt_ab_bench.ps1 `
#       -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\bench_900_mf2p_sep.zxsav" `
#       -SimTicks 360 -TriggerFinalSwarm -OutJson "reports/swarm_ab_mf2p.json"

param(
    [Parameter(Mandatory = $true)][string]$SavePath,
    [int]$SimTicks = 360,
    [switch]$TriggerFinalSwarm,
    [string[]]$Configs = @("baseline", "lossless", "metering", "kinematic", "all"),
    [int]$ParallelWorkers = 4,
    [int]$WaveActiveCap = 0,
    [double]$GameSpeed = 1.0,
    [int]$ControlPort = 27915,
    [int]$TimeoutSeconds = 300,
    [string]$GameDir = "",
    [string]$OutJson = ""
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
$exe = Join-Path $GameDir "TheyAreBillions.exe"
if (-not (Test-Path $exe)) { throw "Game exe not found: $exe" }
if (-not (Test-Path $SavePath)) { throw "Save file not found: $SavePath" }

$RepoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutJson)) {
    $saveTag = [System.IO.Path]::GetFileNameWithoutExtension($SavePath)
    $OutJson = Join-Path $RepoRoot "reports\swarm_opt_ab_${saveTag}.json"
} elseif (-not [System.IO.Path]::IsPathRooted($OutJson)) {
    $OutJson = Join-Path $RepoRoot $OutJson
}
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutJson) | Out-Null

function Stop-TabGame {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 700
}

function Invoke-ControlTool([int]$Port, [string]$Tool, [hashtable]$ArgsMap = @{}, [int]$TimeoutMs = 10000) {
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $iar = $client.BeginConnect("127.0.0.1", $Port, $null, $null)
        if (-not $iar.AsyncWaitHandle.WaitOne(2500)) {
            throw "Connect timeout to 127.0.0.1:$Port"
        }
        $client.EndConnect($iar)
        $stream = $client.GetStream()
        $stream.ReadTimeout = $TimeoutMs
        $stream.WriteTimeout = $TimeoutMs

        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        $writer = New-Object System.IO.StreamWriter($stream, $utf8NoBom)
        $writer.AutoFlush = $true
        $reader = New-Object System.IO.StreamReader($stream, $utf8NoBom)

        $reqObj = @{
            id   = 1
            tool = $Tool
            args = $ArgsMap
        }
        $jsonReq = $reqObj | ConvertTo-Json -Compress -Depth 6
        $writer.WriteLine($jsonReq)
        $line = $reader.ReadLine()
        if ([string]::IsNullOrWhiteSpace($line)) {
            throw "Empty response from ControlServer for tool '$Tool'"
        }
        $resp = $line | ConvertFrom-Json
        if (-not $resp.ok) {
            throw "ControlServer error ($Tool): $($resp.error)"
        }
        return $resp.result
    }
    finally {
        $client.Close()
    }
}

function Parse-ConfigSpec([string]$Spec) {
    # Supports preset names ("default", "baseline", "lossless", "metering", "kinematic", "all")
    # or single-module ablations ("only_m1", "only_m2", "only_m3", "only_m4").
    $s = $Spec.Trim().ToLowerInvariant()
    $cfg = @{
        Name      = $s
        Preset    = "baseline"
        UsePreset = $false
        M1        = "0"
        M2        = "0"
        M3        = "0"
        M4        = "0"
        M5        = "0"
        M6        = "0"
    }
    switch ($s) {
        "default"   { $cfg.Preset = "default";   $cfg.UsePreset = $true }
        "adaptive"  { $cfg.Preset = "default";   $cfg.UsePreset = $true }
        "baseline"  { $cfg.Preset = "baseline";  $cfg.UsePreset = $true }
        "only_m1"   { $cfg.M1 = "1" }
        "only_m2"   { $cfg.M2 = "1" }
        "only_m3"   { $cfg.M3 = "1" }
        "only_m4"   { $cfg.M4 = "1" }
        "lossless"  { $cfg.Preset = "lossless";  $cfg.UsePreset = $true }
        "metering"  { $cfg.Preset = "metering";  $cfg.UsePreset = $true }
        "kinematic" { $cfg.Preset = "kinematic"; $cfg.UsePreset = $true }
        "all"       { $cfg.Preset = "all";       $cfg.UsePreset = $true }
        default     { throw "Unknown config spec: $Spec" }
    }
    return $cfg
}

function Parse-PerfLines([string[]]$Lines) {
    $samples = @()
    $rx = '\[Perf\] tick=(\d+)\s+frame=([\d\.]+)ms\s+logic=([\d\.]+)ms\(wait=([\d\.]+)ms\)\s+phys=([\d\.]+)ms\(x(\d+)/60t\)\s+\|\s+movSync=([\d\.]+)ms.*?pullSync=([\d\.]+)ms.*?physFor1=([\d\.]+)ms\(skip=(\d+)/p\)\s+physFor2=([\d\.]+)ms\s+quant=([\d\.]+)ms\((\d+)/(\d+)\)\s+pIter=(\d+)\s+path=([\d\.]+)ms\((\d+)/t,hit=(\d+)/t\)\s+p1uFast=(\d+)\+(\d+)/t\s+watch=([\d\.]+)ms\((\d+)/t,pre=(\d+)/t,skip=(\d+)/t\)\s+precomp=([\d\.]+)ms\((\d+)/t\)\s+zDorm=(\d+)/(\d+)\s+behSkip=(\d+)/t\s+actEnt=(\d+)/(\d+).*?opt\[p1Par=(\d+)/(\d+)\s+p2Arb=(\d+)\s+flat=(\d+)/t\s+topSel=(\d+)/t\s+hPre=(\d+)/(\d+)/t\s+wHold=(\d+)\(pend=(\d+)\)\s+fKin=(\d+)\(q=(\d+)\)\]'
    foreach ($line in $Lines) {
        $m = [regex]::Match($line, $rx)
        if ($m.Success) {
            $logicMs = [double]$m.Groups[3].Value
            $physMs  = [double]$m.Groups[5].Value
            $physCnt = [int]$m.Groups[6].Value
            $pFor1   = [double]$m.Groups[9].Value
            $pFor2   = [double]$m.Groups[11].Value
            $pullMs  = [double]$m.Groups[8].Value
            $spaceStepEst = [Math]::Max(0.0, $physMs - $pFor1 - $pFor2 - $pullMs)
            $cpuMsptEst   = $logicMs + ($physMs * ($physCnt / 60.0))
            $samples += [ordered]@{
                tick          = [int]$m.Groups[1].Value
                frameMs       = [double]$m.Groups[2].Value
                logicMs       = $logicMs
                waitMs        = [double]$m.Groups[4].Value
                physMs        = $physMs
                physCount60t  = $physCnt
                spaceStepMs   = [Math]::Round($spaceStepEst, 2)
                cpuMsptEst    = [Math]::Round($cpuMsptEst, 2)
                movSyncMs     = [double]$m.Groups[7].Value
                pullSyncMs    = $pullMs
                physFor1Ms    = $pFor1
                phys1Skip     = [int]$m.Groups[10].Value
                physFor2Ms    = $pFor2
                quantMs       = [double]$m.Groups[12].Value
                quantMod      = [int]$m.Groups[13].Value
                quantDyn      = [int]$m.Groups[14].Value
                pIter         = [int]$m.Groups[15].Value
                pathMs        = [double]$m.Groups[16].Value
                pathCalls     = [int]$m.Groups[17].Value
                p1uAccepted   = [int]$m.Groups[19].Value
                p1uRejected   = [int]$m.Groups[20].Value
                watchMs       = [double]$m.Groups[21].Value
                watchCalls    = [int]$m.Groups[22].Value
                watchPreHits  = [int]$m.Groups[23].Value
                precompMs     = [double]$m.Groups[25].Value
                zDorm         = [int]$m.Groups[27].Value
                zTotal        = [int]$m.Groups[28].Value
                actEnt        = [int]$m.Groups[30].Value
                totEnt        = [int]$m.Groups[31].Value
                optP1ParFast  = [int]$m.Groups[32].Value
                optP1ParTotal = [int]$m.Groups[33].Value
                optP2Arb      = [int]$m.Groups[34].Value
                optFlatPerT   = [int]$m.Groups[35].Value
                optTopSelPerT = [int]$m.Groups[36].Value
                optHPreHits   = [int]$m.Groups[37].Value
                optHPreBuilt  = [int]$m.Groups[38].Value
                optWHold      = [int]$m.Groups[39].Value
                optWPend      = [int]$m.Groups[40].Value
                optFKinAvg    = [int]$m.Groups[41].Value
                optFKinQueue  = [int]$m.Groups[42].Value
            }
        }
    }
    return ,$samples
}

function Avg-Prop($Items, [string]$Prop) {
    if (-not $Items -or $Items.Count -eq 0) { return 0.0 }
    $sum = 0.0
    foreach ($it in $Items) { $sum += [double]$it[$Prop] }
    return [Math]::Round($sum / $Items.Count, 2)
}

$expandedConfigs = @()
foreach ($rawSpec in $Configs) {
    foreach ($part in ($rawSpec -split ',')) {
        if (-not [string]::IsNullOrWhiteSpace($part)) { $expandedConfigs += $part.Trim() }
    }
}

$allResults = @()

foreach ($spec in $expandedConfigs) {
    $cfg = Parse-ConfigSpec $spec
    $logName = "TABCoopMod.ab_$($cfg.Name).log"
    $logPath = Join-Path (Join-Path $GameDir "TABCoopMod_Logs") $logName

    Stop-TabGame
    Remove-Item $logPath -Force -ErrorAction SilentlyContinue

    # Clean test harness env and set deterministic solo + control channel + module toggles
    Remove-Item Env:TABCOOP_TEST -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_REPLAY_SAVE -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_ROLE -ErrorAction SilentlyContinue

    $env:TABCOOP_DET_SOLO          = "1"
    $env:TABCOOP_PERF_DIAG         = "1"
    $env:TABCOOP_PARALLEL_WORKERS  = "$ParallelWorkers"
    $env:TABCOOP_CONTROL_PORT      = "$ControlPort"
    $env:TABCOOP_AUTO_SHOT         = "0"
    $env:TABCOOP_AUTO_LOAD_SAVE    = $SavePath
    $env:TABCOOP_CC_INVULN         = "1"
    $env:TABCOOP_LOG_NAME          = $logName

    $env:TABCOOP_SWARM_OPT_PRESET      = $cfg.Preset
    Remove-Item Env:TABCOOP_OPT_PHYS1U_REJECT -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_OPT_PHYS_BRIDGE_PAR -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_OPT_FLAT_MARCH -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_OPT_HUMAN_WATCH_PAR -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_OPT_HUMAN_WATCH_PRECOMP -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_OPT_WAVE_METERING -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_OPT_ROAMER_STAGGER -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_OPT_FAR_KINEMATIC -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_WAVE_ACTIVE_CAP -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_FAR_KIN_MIN_BODIES -ErrorAction SilentlyContinue
    if (-not $cfg.UsePreset) {
        $env:TABCOOP_OPT_PHYS1U_REJECT     = $cfg.M1
        $env:TABCOOP_OPT_PHYS_BRIDGE_PAR   = $cfg.M2
        $env:TABCOOP_OPT_FLAT_MARCH        = $cfg.M3
        $env:TABCOOP_OPT_HUMAN_WATCH_PAR   = $cfg.M4
        $env:TABCOOP_OPT_WAVE_METERING     = $cfg.M5
        $env:TABCOOP_OPT_FAR_KINEMATIC     = $cfg.M6
    }
    if ($WaveActiveCap -gt 0) {
        $env:TABCOOP_WAVE_ACTIVE_CAP       = "$WaveActiveCap"
    }

    Write-Host "`n================================================================"
    Write-Host "[AB-Bench] Running config '$($cfg.Name)' on $([System.IO.Path]::GetFileName($SavePath)) ($SimTicks ticks)..."
    Write-Host "================================================================"

    $loadedState = $null
    for ($launchAttempt = 1; $launchAttempt -le 2 -and -not $loadedState; $launchAttempt++) {
        if ($launchAttempt -gt 1) {
            Write-Host "[AB-Bench] Retry launch #$launchAttempt for config '$($cfg.Name)'..."
            Stop-TabGame
            Remove-Item $logPath -Force -ErrorAction SilentlyContinue
        }
        $proc = Start-Process -FilePath $exe -WorkingDirectory $GameDir -PassThru
        $loadDeadline = (Get-Date).AddSeconds(85)
        while ((Get-Date) -lt $loadDeadline) {
            Start-Sleep -Milliseconds 1200
            if ($proc.HasExited) { break }
            try {
                $st = Invoke-ControlTool -Port $ControlPort -Tool "game_state"
                $sandboxReady = (Test-Path $logPath) -and [bool](Select-String -Path $logPath -Pattern "Deterministic sandbox ENABLED" -Quiet -ErrorAction SilentlyContinue)
                if ($st.levelLoaded -eq $true -and $st.systemEnabled -eq $true -and $sandboxReady) {
                    $loadedState = $st
                    break
                }
            } catch { }
        }
    }
    if (-not $loadedState) {
        Stop-TabGame
        throw "Timed out waiting for levelLoaded=true in config '$($cfg.Name)'"
    }

    # Pause immediately for deterministic setup at exact starting tick
    Invoke-ControlTool -Port $ControlPort -Tool "set_paused" -ArgsMap @{ paused = $true } | Out-Null
    Invoke-ControlTool -Port $ControlPort -Tool "set_cc_invuln" -ArgsMap @{ enabled = $true; persistInSave = $false } | Out-Null

    $swarmTriggerInfo = $null
    if ($TriggerFinalSwarm) {
        $swarmTriggerInfo = Invoke-ControlTool -Port $ControlPort -Tool "trigger_final_swarm"
    }

    $diagStart = Invoke-ControlTool -Port $ControlPort -Tool "swarm_opt_config" -ArgsMap @{ resetCounters = $true }
    $stateStart = Invoke-ControlTool -Port $ControlPort -Tool "game_state"
    $startTick = [int]$stateStart.tick
    $targetTick = $startTick + $SimTicks
    $midTick = $startTick + [int]($SimTicks / 2)
    $diagMid = $null

    Write-Host "[AB-Bench] Loaded at tick=$startTick -> targetTick=$targetTick (liveZ=$($diagStart.liveZombies), pendGen=$($diagStart.pendingGeneratorWaveZombies))"

    if ($GameSpeed -ne 1.0) {
        Invoke-ControlTool -Port $ControlPort -Tool "set_game_speed" -ArgsMap @{ speed = $GameSpeed } | Out-Null
    }
    $swWall = [System.Diagnostics.Stopwatch]::StartNew()
    Invoke-ControlTool -Port $ControlPort -Tool "set_paused" -ArgsMap @{ paused = $false } | Out-Null

    $runDeadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $curTick = $startTick
    while ((Get-Date) -lt $runDeadline) {
        Start-Sleep -Milliseconds 500
        if ($proc.HasExited) { throw "Game process crashed during simulation in config '$($cfg.Name)'" }
        try {
            $stNow = Invoke-ControlTool -Port $ControlPort -Tool "game_state"
            $curTick = [int]$stNow.tick
            if ($stNow.inModal -eq $true) {
                Invoke-ControlTool -Port $ControlPort -Tool "lobby_action" -ArgsMap @{ action = "close_top_modal" } | Out-Null
                Invoke-ControlTool -Port $ControlPort -Tool "set_paused" -ArgsMap @{ paused = $false } | Out-Null
            }
            if (-not $diagMid -and $curTick -ge $midTick) {
                $diagMid = Invoke-ControlTool -Port $ControlPort -Tool "swarm_opt_config"
            }
            if ($curTick -ge $targetTick) {
                Invoke-ControlTool -Port $ControlPort -Tool "set_paused" -ArgsMap @{ paused = $true } | Out-Null
                break
            }
        } catch { }
    }
    $swWall.Stop()

    $diagEnd = Invoke-ControlTool -Port $ControlPort -Tool "swarm_opt_config"
    $stateEnd = Invoke-ControlTool -Port $ControlPort -Tool "game_state"
    $endTick = [int]$stateEnd.tick
    $actualTicks = [Math]::Max(1, $endTick - $startTick)
    $wallSec = [Math]::Round($swWall.Elapsed.TotalSeconds, 2)
    $effectiveWallTps = [Math]::Round($actualTicks / [Math]::Max(0.01, $swWall.Elapsed.TotalSeconds), 2)

    Stop-TabGame

    $logLines = if (Test-Path $logPath) { Get-Content $logPath -Encoding UTF8 } else { @() }
    $errLines = @($logLines | Select-String -Pattern "\[ERROR\]" | ForEach-Object { $_.Line })
    $perfAll  = Parse-PerfLines -Lines $logLines
    # Skip first window if >= 2 windows so FinalSwarm wakeup transient doesn't skew steady-state averages
    $perfSteady = if ($perfAll.Count -ge 2) { @($perfAll | Select-Object -Skip 1) } else { $perfAll }

    $avgFrameMs = Avg-Prop $perfSteady "frameMs"
    $avgFps = if ($avgFrameMs -gt 0) { [Math]::Round(1000.0 / $avgFrameMs, 1) } else { 0.0 }

    $summary = [ordered]@{
        config                   = $cfg.Name
        modules                  = [ordered]@{
            m1Phys1uReject        = [bool]$diagEnd.m1Phys1uReject
            m2PhysBridgePar       = [bool]$diagEnd.m2PhysBridgePar
            m3FlatMarch           = [bool]$diagEnd.m3FlatMarch
            m4HumanWatchPar       = [bool]$diagEnd.m4HumanWatchPar
            m4HumanWatchPrecomp   = [bool]$diagEnd.m4HumanWatchPrecomp
            m5WaveMetering        = [bool]$diagEnd.m5WaveMetering
            m5RoamerStagger       = [bool]$diagEnd.m5RoamerStagger
            m6FarKinematic        = [bool]$diagEnd.m6FarKinematic
            waveActiveCap         = [int]$diagEnd.waveActiveCap
            farKinematicMinActive = [int]$diagEnd.farKinematicMinActive
            farKinematicEngaged   = [bool]$diagEnd.farKinematicEngaged
        }
        ticksSimulated           = $actualTicks
        wallSeconds              = $wallSec
        achievedTps              = $effectiveWallTps
        achievedFps              = $avgFps
        errorCount               = $errLines.Count
        perfWindows              = $perfSteady.Count
        perfAvg                  = [ordered]@{
            cpuMsptEst    = Avg-Prop $perfSteady "cpuMsptEst"
            frameMs       = Avg-Prop $perfSteady "frameMs"
            logicMs       = Avg-Prop $perfSteady "logicMs"
            physMs        = Avg-Prop $perfSteady "physMs"
            spaceStepMs   = Avg-Prop $perfSteady "spaceStepMs"
            physFor1Ms    = Avg-Prop $perfSteady "physFor1Ms"
            physFor2Ms    = Avg-Prop $perfSteady "physFor2Ms"
            quantMs       = Avg-Prop $perfSteady "quantMs"
            quantDyn      = Avg-Prop $perfSteady "quantDyn"
            watchMs       = Avg-Prop $perfSteady "watchMs"
            precompMs     = Avg-Prop $perfSteady "precompMs"
            pathMs        = Avg-Prop $perfSteady "pathMs"
            p1uAccepted   = Avg-Prop $perfSteady "p1uAccepted"
            p1uRejected   = Avg-Prop $perfSteady "p1uRejected"
            optP1ParFast  = Avg-Prop $perfSteady "optP1ParFast"
            optP2Arb      = Avg-Prop $perfSteady "optP2Arb"
            optFlatPerT   = Avg-Prop $perfSteady "optFlatPerT"
            optTopSelPerT = Avg-Prop $perfSteady "optTopSelPerT"
            optHPreHits   = Avg-Prop $perfSteady "optHPreHits"
            optFKinAvg    = Avg-Prop $perfSteady "optFKinAvg"
            optFKinQueue  = Avg-Prop $perfSteady "optFKinQueue"
        }
        mechanics                = [ordered]@{
            startLiveZombies        = [int]$diagStart.liveZombies
            startPendingGenZombies  = [int]$diagStart.pendingGeneratorWaveZombies
            midLiveZombies          = if ($diagMid) { [int]$diagMid.liveZombies } else { -1 }
            midPendingGenZombies    = if ($diagMid) { [int]$diagMid.pendingGeneratorWaveZombies } else { -1 }
            midParkedKinematic      = if ($diagMid) { [int]$diagMid.parkedKinematicZombies } else { -1 }
            midNearCc35             = if ($diagMid) { [int]$diagMid.zombiesNearCc35 } else { -1 }
            midNearCc60             = if ($diagMid) { [int]$diagMid.zombiesNearCc60 } else { -1 }
            endLiveZombies          = [int]$diagEnd.liveZombies
            endPendingGenZombies    = [int]$diagEnd.pendingGeneratorWaveZombies
            endStaggeredPending     = [int]$diagEnd.staggeredRoamersPending
            endParkedKinematic      = [int]$diagEnd.parkedKinematicZombies
            endNearCc35             = [int]$diagEnd.zombiesNearCc35
            endNearCc60             = [int]$diagEnd.zombiesNearCc60
            endTotalZombieHp        = [long]$diagEnd.totalZombieHp
            infectedKilledDelta     = ([int]$diagEnd.infectedKilled - [int]$diagStart.infectedKilled)
            unitsDeadDelta          = ([int]$diagEnd.unitsDead - [int]$diagStart.unitsDead)
            structuresLostDelta     = ([int]$diagEnd.structuresLost - [int]$diagStart.structuresLost)
            goldEnd                 = [int]$stateEnd.resources.gold
            totalZombieConservation = ([int]$diagEnd.liveZombies + [int]$diagEnd.pendingGeneratorWaveZombies + ([int]$diagEnd.infectedKilled - [int]$diagStart.infectedKilled))
        }
        perfSamples              = $perfAll
    }

    Write-Host ("[AB-Bench] {0,-10} | TPS={1,5:F1} | FPS={2,5:F1} | cpuMSPT={3,6:F2}ms | logic={4,5:F2}ms | phys={5,5:F2}ms (step={6,5:F2} f1={7,4:F2} f2={8,4:F2}) | watch+pre={9,5:F2}ms | kills=+{10} | near35={11} | errs={12}" -f `
        $cfg.Name, $effectiveWallTps, $avgFps, $summary.perfAvg.cpuMsptEst, $summary.perfAvg.logicMs, $summary.perfAvg.physMs, `
        $summary.perfAvg.spaceStepMs, $summary.perfAvg.physFor1Ms, $summary.perfAvg.physFor2Ms, `
        ($summary.perfAvg.watchMs + $summary.perfAvg.precompMs), $summary.mechanics.infectedKilledDelta, `
        $summary.mechanics.endNearCc35, $errLines.Count)

    $allResults += $summary
}

$reportObj = [ordered]@{
    generatedAt     = (Get-Date).ToString("o")
    savePath        = $SavePath
    simTicks        = $SimTicks
    triggerSwarm    = [bool]$TriggerFinalSwarm
    parallelWorkers = $ParallelWorkers
    waveActiveCap   = $WaveActiveCap
    gameSpeed       = $GameSpeed
    results         = $allResults
}
$reportObj | ConvertTo-Json -Depth 8 | Set-Content -Path $OutJson -Encoding UTF8
Write-Host "`n[AB-Bench] Saved structured results to: $OutJson"
