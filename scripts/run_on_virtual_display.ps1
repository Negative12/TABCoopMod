# run_on_virtual_display.ps1
# Universal wrapper that runs ANY TABCoopMod PowerShell test script (single-instance, dual/triple-instance,
# or multi-pass sequential replay/bench) completely silently in the background without disturbing the user's
# physical primary screen, stealing focus, changing display topology/DPI scaling, or modifying Configuration.txt.
#
# Backends:
#   -Backend Silent (default): In-process hidden-HWND D3D9 background mode (TABCOOP_SILENT_BG=1).
#       * Zero virtual monitor hot-plug / zero WM_DISPLAYCHANGE / zero DPI scaling glitches on other apps
#       * Zero window flash on primary screen, zero focus steal, zero taskbar/Alt-Tab clutter
#       * Real SoundPlayer_Bass + DXSoundSystem muted at channel level (TABCOOP_BG_AUDIO=bass_muted default)
#       * Auto-heterogeneous per-instance FPS / resolution / aspect ratio / simulated focus (TABCOOP_BG_HETERO=1)
#         so multi-instance & multi-pass sync tests actively expose FPS- and viewport-coupled desyncs
#         (pass -UniformBg for uniform A/B benchmarks, or pipe-separated -BgSize "1920x1080|1280x800" / -BgFps "144|25")
#   -Backend Vdd: Visible Parsec Virtual Display Driver extended monitor (when you want to visually watch
#       the game window on a virtual screen). Launches ParsecDisplay with -silent and passes TABCOOP_WINDOW_BOUNDS
#       + TABCOOP_NO_ACTIVATE so game windows spawn directly on the virtual display without flashing on primary.
#
# Usage:
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
#       -ScriptPath "scripts/run_replay_verify.ps1" `
#       -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -Ticks 120
#
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
#       -ScriptPath "scripts/run_chaos_two_instance.ps1" -HoverSweep `
#       -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -HoldSeconds 30
#
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
#       -ScriptPath "scripts/run_swarm_opt_ab_bench.ps1" -UniformBg -BgSize "1280x720" -BgFps 0

param(
    [Parameter(Mandatory = $true)][string]$ScriptPath,
    [string[]]$ScriptArgs = @(),
    [hashtable]$NamedArgs = @{},
    [ValidateSet("Silent", "Vdd")][string]$Backend = "Silent",
    [string]$BgSize = "",
    [string]$BgFps = "",
    [ValidateSet("bass_muted", "null", "on")][string]$BgAudio = "bass_muted",
    [switch]$UniformBg,
    [switch]$HoverSweep,
    [switch]$AllowAudio,
    [string]$ProcessName = "TheyAreBillions",
    [string]$VddMode = "1920x1080",
    [int]$VddRefreshHz = 60,
    [switch]$EnforceVddMode,
    [ValidateSet("Overlap", "TileHorizontal", "TileGrid")][string]$WindowLayout = "Overlap",
    [switch]$FitToVirtualScreen,
    [switch]$RestoreIfMinimized,
    [int]$WatchIntervalMs = 250,
    [ValidateSet("None", "Auto", "Remove", "Stop")][string]$CleanupAction = "None",
    [string]$ToolDir = "",
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$RemainingArgs
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")

$repoRoot = Resolve-TabRepoRoot
if (-not [System.IO.Path]::IsPathRooted($ScriptPath)) {
    $ScriptPath = Join-Path $repoRoot $ScriptPath
}
$ScriptPath = [System.IO.Path]::GetFullPath($ScriptPath)
if (-not (Test-Path $ScriptPath)) {
    throw "Target script not found: $ScriptPath"
}

$envKeys = @(
    "TABCOOP_VIRTUAL_DISPLAY",
    "TABCOOP_VIRTUAL_DISPLAY_ACTIVE",
    "TABCOOP_SILENT_BG",
    "TABCOOP_BG_HETERO",
    "TABCOOP_BG_SLOT",
    "TABCOOP_BG_SIZE",
    "TABCOOP_BG_FPS",
    "TABCOOP_BG_FOCUS",
    "TABCOOP_BG_AUDIO",
    "TABCOOP_BG_MUTE",
    "TABCOOP_BG_HOVER_SWEEP",
    "TABCOOP_WINDOW_BOUNDS",
    "TABCOOP_NO_ACTIVATE"
)
$savedEnv = @{}
foreach ($k in $envKeys) {
    $savedEnv[$k] = [Environment]::GetEnvironmentVariable($k, "Process")
}

$vddScript = Join-Path $PSScriptRoot "virtual_display.ps1"
$moveScript = Join-Path $PSScriptRoot "move_game_window.ps1"
$preTrayRunning = $false
$preVddCount = 0
$watcherProc = $null
$stopSignal = ""
$watcherLog = ""
$watcherErr = ""

$exitCode = 0
try {
    if ($Backend -eq "Silent") {
        $effectiveAudio = if ($AllowAudio) { "on" } else { $BgAudio }
        $useHetero = -not $UniformBg

        $env:TABCOOP_SILENT_BG = "1"
        $env:TABCOOP_BG_HETERO = if ($useHetero) { "1" } else { "0" }
        $env:TABCOOP_BG_AUDIO = $effectiveAudio
        $env:TABCOOP_BG_HOVER_SWEEP = if ($HoverSweep) { "1" } else { "0" }
        if (-not [string]::IsNullOrWhiteSpace($BgSize)) {
            $env:TABCOOP_BG_SIZE = $BgSize
        } else {
            Remove-Item Env:TABCOOP_BG_SIZE -ErrorAction SilentlyContinue
        }
        if (-not [string]::IsNullOrWhiteSpace($BgFps)) {
            $env:TABCOOP_BG_FPS = $BgFps
        } else {
            Remove-Item Env:TABCOOP_BG_FPS -ErrorAction SilentlyContinue
        }
        Remove-Item Env:TABCOOP_BG_MUTE -ErrorAction SilentlyContinue
        Remove-Item Env:TABCOOP_BG_SLOT -ErrorAction SilentlyContinue
        Remove-Item Env:TABCOOP_BG_FOCUS -ErrorAction SilentlyContinue
        $env:TABCOOP_VIRTUAL_DISPLAY = "0"
        $env:TABCOOP_VIRTUAL_DISPLAY_ACTIVE = "1"
        Remove-Item Env:TABCOOP_WINDOW_BOUNDS -ErrorAction SilentlyContinue
        Remove-Item Env:TABCOOP_NO_ACTIVATE -ErrorAction SilentlyContinue

        $sizeLabel = if ($BgSize) { $BgSize } elseif ($useHetero) { "hetero(1600x900|1280x800|1440x900)" } else { "1280x720" }
        $fpsLabel = if ($BgFps) { $BgFps } elseif ($useHetero) { "hetero(120|30|48)" } else { "60" }
        Write-Host ("[bg-runner] Silent background mode active: hetero={0}, size={1}, fps={2}, audio={3}, hoverSweep={4} (zero virtual display hotplug)" -f `
            $useHetero, $sizeLabel, $fpsLabel, $effectiveAudio, [bool]$HoverSweep)
    }
    else {
        $preTrayRunning = [bool](Get-Process -Name ParsecDisplay -ErrorAction SilentlyContinue)
        $preVddArgs = @("-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", $vddScript, "-Action", "Status", "-Json")
        if (-not [string]::IsNullOrWhiteSpace($ToolDir)) { $preVddArgs += @("-ToolDir", $ToolDir) }
        try {
            $preStatus = (& pwsh @preVddArgs | Out-String) | ConvertFrom-Json
            if ($preStatus -and $preStatus.vddAdapters) { $preVddCount = @($preStatus.vddAdapters).Count }
        } catch { }

        $ensureArgs = @(
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", $vddScript,
            "-Action", "Ensure",
            "-Mode", $VddMode,
            "-RefreshHz", "$VddRefreshHz",
            "-Json"
        )
        if ($EnforceVddMode) { $ensureArgs += "-EnforceMode" }
        if (-not [string]::IsNullOrWhiteSpace($ToolDir)) { $ensureArgs += @("-ToolDir", $ToolDir) }

        $vddJson = (& pwsh @ensureArgs | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($vddJson)) {
            throw "Failed to ensure Parsec virtual display before running '$ScriptPath'."
        }
        $vddInfo = $vddJson | ConvertFrom-Json
        Write-Host ("[vdd-runner] Virtual display ready: {0} ({1},{2} {3}x{4}@{5}Hz, trayPid={6})" -f `
            $vddInfo.deviceName, $vddInfo.x, $vddInfo.y, $vddInfo.width, $vddInfo.height, $vddInfo.hz, $vddInfo.trayPid)

        $stopSignal = Join-Path $env:TEMP ("tab_vdd_stop_{0}_{1}.flag" -f $PID, ([Guid]::NewGuid().ToString("N").Substring(0, 8)))
        $watcherLog = Join-Path $env:TEMP ("tab_vdd_watch_{0}_{1}.log" -f $PID, ([Guid]::NewGuid().ToString("N").Substring(0, 8)))
        $watcherErr = Join-Path $env:TEMP ("tab_vdd_watch_{0}_{1}.err" -f $PID, ([Guid]::NewGuid().ToString("N").Substring(0, 8)))
        Remove-Item $stopSignal, $watcherLog, $watcherErr -Force -ErrorAction SilentlyContinue

        $watcherArgs = @(
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", $moveScript,
            "-ProcessName", $ProcessName,
            "-Layout", $WindowLayout,
            "-WatchSeconds", "-1",
            "-WatchIntervalMs", "$WatchIntervalMs",
            "-StopSignalFile", $stopSignal,
            "-TargetDevice", $vddInfo.deviceName,
            "-Mode", $VddMode,
            "-RefreshHz", "$VddRefreshHz"
        )
        if ($FitToVirtualScreen) { $watcherArgs += "-FitToVirtualScreen" }
        if ($RestoreIfMinimized) { $watcherArgs += "-RestoreIfMinimized" }
        if (-not [string]::IsNullOrWhiteSpace($ToolDir)) { $watcherArgs += @("-ToolDir", $ToolDir) }

        $watcherProc = Start-Process -FilePath "pwsh" -ArgumentList $watcherArgs -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput $watcherLog -RedirectStandardError $watcherErr

        Remove-Item Env:TABCOOP_SILENT_BG -ErrorAction SilentlyContinue
        $env:TABCOOP_VIRTUAL_DISPLAY = "1"
        $env:TABCOOP_VIRTUAL_DISPLAY_ACTIVE = "1"
        # Spawn windows directly on the virtual display without flashing on primary or stealing focus.
        $env:TABCOOP_WINDOW_BOUNDS = "{0},{1},{2},{3}" -f $vddInfo.x, $vddInfo.y, $vddInfo.width, $vddInfo.height
        $env:TABCOOP_NO_ACTIVATE = "1"
    }

    $allTokens = @()
    if ($ScriptArgs) { $allTokens += $ScriptArgs }
    if ($RemainingArgs) {
        foreach ($tok in $RemainingArgs) {
            if ($tok -ne "--") { $allTokens += $tok }
        }
    }

    Write-Host ("[{0}-runner] Executing: {1}" -f $Backend.ToLowerInvariant(), $ScriptPath)
    $global:LASTEXITCODE = 0

    if ($NamedArgs -and $NamedArgs.Count -gt 0 -and $allTokens.Count -eq 0) {
        & $ScriptPath @NamedArgs
        if ($null -ne $LASTEXITCODE) { $exitCode = [int]$LASTEXITCODE }
    }
    elseif ($NamedArgs -and $NamedArgs.Count -gt 0) {
        & $ScriptPath @NamedArgs @allTokens
        if ($null -ne $LASTEXITCODE) { $exitCode = [int]$LASTEXITCODE }
    }
    else {
        $pwshCmd = @("-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", $ScriptPath) + $allTokens
        & pwsh @pwshCmd
        $exitCode = [int]$LASTEXITCODE
    }
}
finally {
    foreach ($k in $envKeys) {
        $prev = $savedEnv[$k]
        if ($null -eq $prev) {
            [Environment]::SetEnvironmentVariable($k, $null, "Process")
        } else {
            [Environment]::SetEnvironmentVariable($k, $prev, "Process")
        }
    }

    if ($Backend -eq "Vdd") {
        if (-not [string]::IsNullOrWhiteSpace($stopSignal)) {
            try { [System.IO.File]::WriteAllText($stopSignal, "stop") } catch { }
        }
        if ($watcherProc -and -not $watcherProc.HasExited) {
            if (-not $watcherProc.WaitForExit(3000)) {
                try { $watcherProc.Kill() } catch { }
            }
        }
        foreach ($wf in @($watcherLog, $watcherErr)) {
            if (-not [string]::IsNullOrWhiteSpace($wf) -and (Test-Path $wf)) {
                foreach ($line in (Get-Content $wf -Encoding UTF8 -ErrorAction SilentlyContinue)) {
                    if (-not [string]::IsNullOrWhiteSpace($line)) {
                        Write-Host "[vdd-watcher] $line"
                    }
                }
            }
        }
        if (-not [string]::IsNullOrWhiteSpace($stopSignal)) {
            Remove-Item $stopSignal, $watcherLog, $watcherErr -Force -ErrorAction SilentlyContinue
        }

        $effectiveCleanup = $CleanupAction
        if ($CleanupAction -eq "Auto") {
            if (-not $preTrayRunning) { $effectiveCleanup = "Stop" }
            elseif ($preVddCount -eq 0) { $effectiveCleanup = "Remove" }
            else { $effectiveCleanup = "None" }
        }

        if ($effectiveCleanup -eq "Remove" -or $effectiveCleanup -eq "Stop") {
            $cleanArgs = @("-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", $vddScript, "-Action", $effectiveCleanup)
            if (-not [string]::IsNullOrWhiteSpace($ToolDir)) { $cleanArgs += @("-ToolDir", $ToolDir) }
            & pwsh @cleanArgs | Out-Host
        }
    }
}

exit $exitCode
