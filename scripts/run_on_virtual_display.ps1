# run_on_virtual_display.ps1
# Universal wrapper that runs ANY TABCoopMod PowerShell test script (single-instance, dual/triple-instance,
# or multi-pass sequential replay/bench) while continuously pinning all launched game windows onto
# the Parsec virtual display without modifying the wrapped script or the user's Configuration.txt.
#
# Usage:
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
#       -ScriptPath "scripts/run_replay_verify.ps1" `
#       -ScriptArgs @("-SavePath", "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav", "-Ticks", "120")
#
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
#       -ScriptPath "scripts/verify_lobby_flow.ps1" -WindowLayout TileHorizontal
#
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
#       -ScriptPath "scripts/run_chaos_two_instance.ps1" -CleanupAction Auto `
#       -- -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -HoldSeconds 30

param(
    [Parameter(Mandatory = $true)][string]$ScriptPath,
    [string[]]$ScriptArgs = @(),
    [hashtable]$NamedArgs = @{},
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

$vddScript = Join-Path $PSScriptRoot "virtual_display.ps1"
$moveScript = Join-Path $PSScriptRoot "move_game_window.ps1"

$preTrayRunning = [bool](Get-Process -Name ParsecDisplay -ErrorAction SilentlyContinue)
$preVddArgs = @("-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", $vddScript, "-Action", "Status", "-Json")
if (-not [string]::IsNullOrWhiteSpace($ToolDir)) { $preVddArgs += @("-ToolDir", $ToolDir) }
$preVddCount = 0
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

$prevVddEnv = $env:TABCOOP_VIRTUAL_DISPLAY
$prevVddActiveEnv = $env:TABCOOP_VIRTUAL_DISPLAY_ACTIVE
$env:TABCOOP_VIRTUAL_DISPLAY = "1"
$env:TABCOOP_VIRTUAL_DISPLAY_ACTIVE = "1"

$exitCode = 0
try {
    $allTokens = @()
    if ($ScriptArgs) { $allTokens += $ScriptArgs }
    if ($RemainingArgs) {
        foreach ($tok in $RemainingArgs) {
            if ($tok -ne "--") { $allTokens += $tok }
        }
    }

    Write-Host ("[vdd-runner] Executing: {0}" -f $ScriptPath)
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
    if ($null -eq $prevVddEnv) { Remove-Item Env:TABCOOP_VIRTUAL_DISPLAY -ErrorAction SilentlyContinue }
    else { $env:TABCOOP_VIRTUAL_DISPLAY = $prevVddEnv }

    if ($null -eq $prevVddActiveEnv) { Remove-Item Env:TABCOOP_VIRTUAL_DISPLAY_ACTIVE -ErrorAction SilentlyContinue }
    else { $env:TABCOOP_VIRTUAL_DISPLAY_ACTIVE = $prevVddActiveEnv }

    try {
        [System.IO.File]::WriteAllText($stopSignal, "stop")
    } catch { }
    if ($watcherProc -and -not $watcherProc.HasExited) {
        if (-not $watcherProc.WaitForExit(3000)) {
            try { $watcherProc.Kill() } catch { }
        }
    }
    foreach ($wf in @($watcherLog, $watcherErr)) {
        if (Test-Path $wf) {
            foreach ($line in (Get-Content $wf -Encoding UTF8 -ErrorAction SilentlyContinue)) {
                if (-not [string]::IsNullOrWhiteSpace($line)) {
                    Write-Host "[vdd-watcher] $line"
                }
            }
        }
    }
    Remove-Item $stopSignal, $watcherLog, $watcherErr -Force -ErrorAction SilentlyContinue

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

exit $exitCode
