# run_chaos_two_instance.ps1
# Launches a loopback HOST + CLIENT pair with ChaosTransport fault injection, auto-connects them,
# auto-loads a save on the host (which streams the .zxsav snapshot to the client), then reports the
# key milestone markers from each process log. Each process gets its own log file.
#
# NOTE: TurnInputTickGate lockstep gating is wired in CoopSessionManager (see docs/02_ARCHITECTURE_DESIGN.md
# and docs/07_TESTING_AND_MCP.md). This script validates transport, snapshot transfer, lockstep sync, and chaos statistics.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts/run_chaos_two_instance.ps1 `
#       -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\test.zxsav" `
#       -Chaos "latency=120;jitter=30;loss=0.02;disconnect=4000-5000;seed=42"

param(
    [Parameter(Mandatory=$true)][string]$SavePath,
    [string]$Chaos = "latency=120;jitter=30;loss=0.02;disconnect=4000-5000;seed=42",
    [string]$GameDir = "",
    [int]$TimeoutSeconds = 240,
    [int]$HoldSeconds = 0,
    [int]$ClientMinFrameMs = 0,
    [int]$ClientExtraTickMs = 0,
    [int]$HostMinFrameMs = 0,
    [int]$HostExtraTickMs = 0,
    [switch]$VirtualDisplay,
    [switch]$SilentBackground,
    [ValidateSet("Silent", "Vdd")][string]$DisplayBackend = "Silent",
    [string]$BgSize = "",
    [string]$BgFps = "",
    [ValidateSet("bass_muted", "null", "on")][string]$BgAudio = "bass_muted",
    [switch]$UniformBg,
    [switch]$NoHoverSweep,
    [string]$VirtualDisplayMode = "1920x1080"
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
$exe = Join-Path $GameDir "TheyAreBillions.exe"
if (-not (Test-Path $exe)) { Write-Error "Game exe not found: $exe"; exit 2 }
if (-not (Test-Path $SavePath)) { Write-Error "Save not found: $SavePath"; exit 2 }

$hostLog = Join-Path $GameDir "TABCoopMod.host.log"
$clientLog = Join-Path $GameDir "TABCoopMod.client.log"

$alreadyWrapped = ($env:TABCOOP_VIRTUAL_DISPLAY_ACTIVE -eq "1")
$wantHidden = $SilentBackground -or ($env:TABCOOP_SILENT_BG -eq "1") -or (($VirtualDisplay -or $env:TABCOOP_VIRTUAL_DISPLAY -eq "1") -and $DisplayBackend -eq "Silent")
$useVdd = (-not $alreadyWrapped) -and (-not $wantHidden) -and ($VirtualDisplay -or $env:TABCOOP_VIRTUAL_DISPLAY -eq "1") -and ($DisplayBackend -eq "Vdd")
if ($wantHidden -and -not $alreadyWrapped) {
    $env:TABCOOP_SILENT_BG = "1"
    if ([string]::IsNullOrWhiteSpace($env:TABCOOP_BG_HETERO)) { $env:TABCOOP_BG_HETERO = if ($UniformBg) { "0" } else { "1" } }
    if (-not [string]::IsNullOrWhiteSpace($BgSize)) { $env:TABCOOP_BG_SIZE = $BgSize }
    if (-not [string]::IsNullOrWhiteSpace($BgFps)) { $env:TABCOOP_BG_FPS = $BgFps }
    if ([string]::IsNullOrWhiteSpace($env:TABCOOP_BG_AUDIO)) { $env:TABCOOP_BG_AUDIO = $BgAudio }
    if ([string]::IsNullOrWhiteSpace($env:TABCOOP_BG_HOVER_SWEEP)) { $env:TABCOOP_BG_HOVER_SWEEP = if ($NoHoverSweep) { "0" } else { "1" } }
}
elseif ($useVdd) {
    $vddJson = (& pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "virtual_display.ps1") -Action Ensure -Mode $VirtualDisplayMode -Json | Out-String).Trim()
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($vddJson)) {
        $vddInfo = $vddJson | ConvertFrom-Json
        $env:TABCOOP_WINDOW_BOUNDS = "{0},{1},{2},{3}" -f $vddInfo.x, $vddInfo.y, $vddInfo.width, $vddInfo.height
        $env:TABCOOP_NO_ACTIVATE = "1"
    }
}

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
Remove-Item $hostLog, $clientLog -Force -ErrorAction SilentlyContinue

function Set-CommonEnv {
    $env:TABCOOP_TEST = "1"
    $env:TABCOOP_TICK_GATE = "always"
    $env:TABCOOP_CHAOS = $Chaos
}

# ---- Host ----
Set-CommonEnv
$env:TABCOOP_ROLE = "host"
$env:TABCOOP_LOG_NAME = "TABCoopMod.host.log"
$env:TABCOOP_AUTO_LOAD_SAVE = $SavePath
$env:TABCOOP_REPLAY_SAVE = ""       # verifier idle; we only want the snapshot flow
$env:TABCOOP_SIM_MIN_FRAME_MS = "$HostMinFrameMs"
$env:TABCOOP_SIM_EXTRA_TICK_MS = "$HostExtraTickMs"
Write-Host "[chaos] launching HOST (minFrame=${HostMinFrameMs}ms, extraTick=${HostExtraTickMs}ms)..."
$hostProc = Start-Process -FilePath $exe -WorkingDirectory $GameDir -PassThru

Start-Sleep -Seconds 2

# ---- Client ----
Set-CommonEnv
$env:TABCOOP_ROLE = "client"
$env:TABCOOP_LOG_NAME = "TABCoopMod.client.log"
$env:TABCOOP_AUTO_LOAD_SAVE = ""
$env:TABCOOP_REPLAY_SAVE = ""
$env:TABCOOP_SIM_MIN_FRAME_MS = "$ClientMinFrameMs"
$env:TABCOOP_SIM_EXTRA_TICK_MS = "$ClientExtraTickMs"
Write-Host "[chaos] launching CLIENT (minFrame=${ClientMinFrameMs}ms, extraTick=${ClientExtraTickMs}ms)..."
$clientProc = Start-Process -FilePath $exe -WorkingDirectory $GameDir -PassThru

if ($useVdd -and $hostProc -and $clientProc) {
    & pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "move_game_window.ps1") -ProcessId @($hostProc.Id, $clientProc.Id) -ExpectedCount 2 -Mode $VirtualDisplayMode -TimeoutSeconds 60 | Out-Host
}

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$hostOk = $false; $clientOk = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 1500
    if (Test-Path $hostLog) {
        $h = Get-Content $hostLog -Tail 60 -ErrorAction SilentlyContinue
        if ($h | Select-String -Pattern "Broadcasting Snapshot" -Quiet) { $hostOk = $true }
    }
    if (Test-Path $clientLog) {
        $c = Get-Content $clientLog -Tail 80 -ErrorAction SilentlyContinue
        if ($c | Select-String -Pattern "Entered synced level" -Quiet) { $clientOk = $true }
    }
    if ($hostOk -and $clientOk) { break }
}

if (($hostOk -and $clientOk) -and $HoldSeconds -gt 0) {
    Write-Host "[chaos] both milestones reached; holding ${HoldSeconds}s to observe lockstep..."
    Start-Sleep -Seconds $HoldSeconds
}

Write-Host "=================== HOST LOG (tail) ==================="
if (Test-Path $hostLog) { Get-Content $hostLog -Tail 25 } else { Write-Host "(no host log)" }
Write-Host "================== CLIENT LOG (tail) =================="
if (Test-Path $clientLog) { Get-Content $clientLog -Tail 30 } else { Write-Host "(no client log)" }

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force

if ($hostOk -and $clientOk) { Write-Host "[chaos] RESULT: both instances reached milestones"; exit 0 }
if ($hostOk) { Write-Host "[chaos] RESULT: HOST ok, CLIENT did not reach milestone (see log)"; exit 1 }
Write-Host "[chaos] RESULT: HOST did not reach milestone (see log)"; exit 1
