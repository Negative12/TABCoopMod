# run_hetero_replay_audit.ps1
# Tier 0: Offline two-process heterogeneous determinism audit.
# Runs Pass 1 once with standard baseline settings, then runs Pass 2 under isolated heterogeneous
# CPU / FPU / worker / frame-jank probes and compares timeline hashes + entity positions.

param(
    [Parameter(Mandatory=$true)][string]$SavePath,
    [int]$Ticks = 300,
    [string]$GameDir = "",
    [int]$TimeoutSeconds = 210,
    [string[]]$Probes = @("H1_NoAVX", "H3_Worker1", "H4_LowFpsJank", "H2a_MxcsrFtz", "H2b_PhysUlp2")
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $GameDir "TheyAreBillions.exe"
if (-not (Test-Path $exe)) { Write-Error "Game exe not found: $exe"; exit 2 }
if (-not (Test-Path $SavePath)) { Write-Error "Save not found: $SavePath"; exit 2 }

function Stop-Game {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
}

function Invoke-ReplayPass {
    param(
        [string]$Label,
        [int]$RunIdx,
        [hashtable]$ExtraEnv = @{},
        [int]$AffinityMask = 0
    )
    Stop-Game
    $logName = "TABCoopMod.tier0_$Label.log"
    $logPath = Join-Path $GameDir $logName
    Remove-Item $logPath -Force -ErrorAction SilentlyContinue

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.WorkingDirectory = $GameDir
    $psi.UseShellExecute = $false

    # Clean baseline test env
    foreach ($k in @(
        "COMPlus_EnableAVX", "COMPlus_EnableAVX2", "COMPlus_EnableFMA", "COMPlus_EnableSSE41",
        "TABCOOP_HETERO_PHYS_ULP", "TABCOOP_HETERO_MXCSR", "TABCOOP_SIM_MIN_FRAME_MS",
        "TABCOOP_SIM_EXTRA_TICK_MS", "TABCOOP_SIM_JANK_SPIKE", "TABCOOP_PARALLEL_WORKERS"
    )) {
        $psi.EnvironmentVariables.Remove($k)
    }

    $psi.EnvironmentVariables["TABCOOP_TEST"] = "1"
    $psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = $logName
    $psi.EnvironmentVariables["TABCOOP_AUTO_LOAD_SAVE"] = $SavePath
    $psi.EnvironmentVariables["TABCOOP_REPLAY_SAVE"] = $SavePath
    $psi.EnvironmentVariables["TABCOOP_REPLAY_TICKS"] = "$Ticks"
    $psi.EnvironmentVariables["TABCOOP_REPLAY_RUN"] = "$RunIdx"
    $psi.EnvironmentVariables["TABCOOP_TICK_GATE"] = "always"
    $psi.EnvironmentVariables["TABCOOP_INTERCEPT"] = "0"
    $psi.EnvironmentVariables["TABCOOP_POS_DUMP"] = "1"
    $psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = "0"

    foreach ($kv in $ExtraEnv.GetEnumerator()) {
        $psi.EnvironmentVariables[$kv.Key] = "$($kv.Value)"
    }

    Write-Host "[Tier0] Running '$Label' ($Ticks ticks)..."
    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($AffinityMask -gt 0) {
        try { $proc.ProcessorAffinity = [IntPtr]$AffinityMask } catch { }
    }

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $verdict = "TIMEOUT"
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 800
        if ($proc.HasExited) {
            if (Test-Path $logPath) {
                $tail = Get-Content $logPath -Tail 50 -ErrorAction SilentlyContinue
                if ($tail | Select-String -Pattern "SINGLE-PASS RUN $RunIdx DONE" -Quiet) { $verdict = "DONE" }
                else { $verdict = "EXITED($($proc.ExitCode))" }
            } else {
                $verdict = "EXITED_NO_LOG"
            }
            break
        }
        if (Test-Path $logPath) {
            $tail = Get-Content $logPath -Tail 40 -ErrorAction SilentlyContinue
            if ($tail | Select-String -Pattern "ReplayVerifier FAIL|FALLBACK_REQUIRED" -Quiet) { $verdict = "FAIL"; break }
            if ($tail | Select-String -Pattern "SINGLE-PASS RUN $RunIdx DONE" -Quiet) { $verdict = "DONE"; break }
        }
    }
    Stop-Game
    return [pscustomobject]@{ Label = $Label; Verdict = $verdict; LogPath = $logPath }
}

$baseRes = Invoke-ReplayPass -Label "Baseline_W4_AVX" -RunIdx 1 -ExtraEnv @{ "TABCOOP_PARALLEL_WORKERS" = "4" }
if ($baseRes.Verdict -ne "DONE") {
    Write-Error "[Tier0] Baseline pass failed: $($baseRes.Verdict)"
    exit 1
}

$baseTimeline = Join-Path $GameDir "coop_replay_base.timeline"
$basePos = Join-Path $GameDir "coop_pos_base.txt"
Copy-Item (Join-Path $GameDir "coop_replay_run1.timeline") $baseTimeline -Force
if (Test-Path (Join-Path $GameDir "coop_pos_run1.txt")) {
    Copy-Item (Join-Path $GameDir "coop_pos_run1.txt") $basePos -Force
}

$probeDefs = @{
    "H1_NoAVX" = @{
        "TABCOOP_PARALLEL_WORKERS" = "4"
        "COMPlus_EnableAVX" = "0"
        "COMPlus_EnableAVX2" = "0"
        "COMPlus_EnableFMA" = "0"
        "COMPlus_EnableSSE41" = "0"
    }
    "H3_Worker1" = @{
        "TABCOOP_PARALLEL_WORKERS" = "1"
    }
    "H4_LowFpsJank" = @{
        "TABCOOP_PARALLEL_WORKERS" = "2"
        "TABCOOP_SIM_MIN_FRAME_MS" = "60"
        "TABCOOP_SIM_JANK_SPIKE" = "150:1500"
    }
    "H2a_MxcsrFtz" = @{
        "TABCOOP_PARALLEL_WORKERS" = "4"
        "TABCOOP_HETERO_MXCSR" = "ftz"
    }
    "H2b_PhysUlp2" = @{
        "TABCOOP_PARALLEL_WORKERS" = "4"
        "TABCOOP_DET_PHYSICS" = "0"
        "TABCOOP_HETERO_PHYS_ULP" = "2"
    }
    "H2c_DetPhysLogicUlp2" = @{
        "TABCOOP_PARALLEL_WORKERS" = "4"
        "TABCOOP_DET_PHYSICS" = "1"
        "TABCOOP_HETERO_LOGIC_ULP" = "2"
    }
}

$summary = @()
foreach ($pName in $Probes) {
    if (-not $probeDefs.ContainsKey($pName)) {
        Write-Warning "Unknown probe '$pName', skipping."
        continue
    }
    $res = Invoke-ReplayPass -Label $pName -RunIdx 2 -ExtraEnv $probeDefs[$pName]
    $run2Timeline = Join-Path $GameDir "coop_replay_run2.timeline"
    $run2Pos = Join-Path $GameDir "coop_pos_run2.txt"

    $hashOut = ""
    $hashOk = $false
    if ($res.Verdict -eq "DONE" -and (Test-Path $run2Timeline)) {
        $hashOut = (& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ScriptDir "compare_hashes.ps1") -Run1 $baseTimeline -Run2 $run2Timeline 2>&1 | Out-String).Trim()
        $hashOk = ($LASTEXITCODE -eq 0)
    }

    $posSummary = ""
    if ($res.Verdict -eq "DONE" -and (Test-Path $basePos) -and (Test-Path $run2Pos)) {
        $posLines = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ScriptDir "compare_pos.ps1") -Run1 $basePos -Run2 $run2Pos 2>&1
        $posSummary = ($posLines | Select-String -Pattern "common=|PASS|ID set" | ForEach-Object { $_.Line }) -join " | "
    }

    $errCount = 0
    if (Test-Path $res.LogPath) {
        $errCount = @(Select-String -Path $res.LogPath -Pattern "\[ERROR\]" -SimpleMatch).Count
    }

    $lastLine = ($hashOut -split "`r?`n" | Select-Object -Last 1)
    $summary += [pscustomobject]@{
        Probe = $pName
        RunVerdict = $res.Verdict
        Identical = $hashOk
        Errors = $errCount
        HashResult = $lastLine
        PosResult = $posSummary
    }
}

Write-Host ""
Write-Host "==================== TIER 0 HETEROGENEOUS REPLAY SUMMARY ===================="
$summary | Format-Table -AutoSize
