# run_game_with_control.ps1
# Launches TheyAreBillions with the in-process MCP control server enabled (127.0.0.1:ControlPort),
# optionally auto-loading a save so the game lands in a playable level. The replay verifier is kept OFF.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts/run_game_with_control.ps1 `
#       -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav"

param(
    [string]$SavePath = "",
    [int]$ControlPort = 27901,
    [string]$GameDir = "",
    [string]$ShotDir = "",
    [switch]$NoAutoLoad,
    [switch]$AutoShotOff,
    [switch]$VirtualDisplay,
    [switch]$SilentBackground,
    [ValidateSet("Silent", "Vdd")][string]$DisplayBackend = "Silent",
    [string]$BgSize = "1280x720",
    [ValidateSet("bass_muted", "null", "on")][string]$BgAudio = "bass_muted",
    [string]$VirtualDisplayMode = "1920x1080"
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
$exe = Join-Path $GameDir "TheyAreBillions.exe"
if (-not (Test-Path $exe)) { Write-Error "Game exe not found: $exe"; exit 2 }

# Screenshots go to the workspace (repo) by default so they are easy to review / read back.
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
if ([string]::IsNullOrEmpty($ShotDir)) { $ShotDir = Join-Path $RepoRoot "tabcoop_shots" }
New-Item -ItemType Directory -Force -Path $ShotDir | Out-Null

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

$env:TABCOOP_CONTROL_PORT = "$ControlPort"
$env:TABCOOP_SHOT_DIR = $ShotDir
if ($AutoShotOff) { $env:TABCOOP_AUTO_SHOT = "0" } else { $env:TABCOOP_AUTO_SHOT = "1" }

Remove-Item Env:TABCOOP_TEST -ErrorAction SilentlyContinue
Remove-Item Env:TABCOOP_REPLAY_SAVE -ErrorAction SilentlyContinue

if (-not $NoAutoLoad -and $SavePath) {
    $env:TABCOOP_AUTO_LOAD_SAVE = $SavePath
} else {
    Remove-Item Env:TABCOOP_AUTO_LOAD_SAVE -ErrorAction SilentlyContinue
}

$alreadyWrapped = ($env:TABCOOP_VIRTUAL_DISPLAY_ACTIVE -eq "1")
$wantHidden = $SilentBackground -or ($env:TABCOOP_SILENT_BG -eq "1") -or (($VirtualDisplay -or $env:TABCOOP_VIRTUAL_DISPLAY -eq "1") -and $DisplayBackend -eq "Silent")
$useVdd = (-not $alreadyWrapped) -and (-not $wantHidden) -and ($VirtualDisplay -or $env:TABCOOP_VIRTUAL_DISPLAY -eq "1") -and ($DisplayBackend -eq "Vdd")

if ($wantHidden -and -not $alreadyWrapped) {
    $env:TABCOOP_SILENT_BG = "1"
    if ([string]::IsNullOrWhiteSpace($env:TABCOOP_BG_SIZE)) { $env:TABCOOP_BG_SIZE = $BgSize }
    if ([string]::IsNullOrWhiteSpace($env:TABCOOP_BG_AUDIO)) { $env:TABCOOP_BG_AUDIO = $BgAudio }
}
elseif ($useVdd) {
    $vddJson = (& pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "virtual_display.ps1") -Action Ensure -Mode $VirtualDisplayMode -Json | Out-String).Trim()
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($vddJson)) {
        $vddInfo = $vddJson | ConvertFrom-Json
        $env:TABCOOP_WINDOW_BOUNDS = "{0},{1},{2},{3}" -f $vddInfo.x, $vddInfo.y, $vddInfo.width, $vddInfo.height
        $env:TABCOOP_NO_ACTIVATE = "1"
    }
}

$proc = Start-Process -FilePath $exe -WorkingDirectory $GameDir -PassThru
if ($useVdd -and $proc) {
    & pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "move_game_window.ps1") -ProcessId @($proc.Id) -Mode $VirtualDisplayMode -TimeoutSeconds 60 | Out-Host
}
$auto = if ($SavePath -and -not $NoAutoLoad) { $SavePath } else { "no" }
$bgLabel = if ($wantHidden) {
    $sz = if ($env:TABCOOP_BG_SIZE) { $env:TABCOOP_BG_SIZE } elseif ($env:TABCOOP_BG_HETERO -eq "1") { "hetero" } else { $BgSize }
    $au = if ($env:TABCOOP_BG_AUDIO) { $env:TABCOOP_BG_AUDIO } else { $BgAudio }
    "silent($sz,$au)"
} elseif ($useVdd) { "vdd($VirtualDisplayMode)" } else { "normal" }
Write-Host "Launched TheyAreBillions (pid=$($proc.Id)). Control port=$ControlPort  autoLoad=$auto  autoShot=$($env:TABCOOP_AUTO_SHOT)  shotDir=$ShotDir  display=$bgLabel"
