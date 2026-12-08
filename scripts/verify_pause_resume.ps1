param(
    [string]$GameDir = "",
    [string]$SaveName = "bench_900_archon2p",
    [ValidateSet("Archon", "MultiFaction")][string]$Mode = "Archon",
    [int]$InputDelay = 3,
    [int]$Cycles = 2,
    [int]$BootTimeoutSec = 60,
    [int]$LoadTimeoutSec = 120,
    [string]$ShotDir = ""
)

# Regression test for the pause -> countdown -> resume deadlock (repeated "Resume in 3..2..1").
# Loopback is always "fast local" (input delay 1), so TABCOOP_FORCE_INPUT_DELAY emulates the
# 2..4 tick delay of real cross-machine sessions where the deadlock showed up.

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir

function Invoke-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{})
    $client = New-Object System.Net.Sockets.TcpClient
    $client.ReceiveTimeout = 8000
    $client.SendTimeout = 5000
    $client.Connect("127.0.0.1", $Port)
    try {
        $stream = $client.GetStream()
        $writer = New-Object System.IO.StreamWriter($stream, [System.Text.Encoding]::UTF8)
        $writer.AutoFlush = $true
        $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
        $payload = @{ id = 1; tool = $Cmd; args = $Params } | ConvertTo-Json -Depth 6 -Compress
        $writer.WriteLine($payload)
        $line = $reader.ReadLine()
        if ([string]::IsNullOrEmpty($line)) { throw "Empty response from port $Port for $Cmd" }
        $obj = $line | ConvertFrom-Json
        if (-not $obj.ok) { throw "Control error ($Port/$Cmd): $($obj.error)" }
        return $obj.result
    }
    finally { $client.Close() }
}

function Try-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{})
    try { return Invoke-Control -Port $Port -Cmd $Cmd -Params $Params }
    catch { return $null }
}

function Wait-Until {
    param([scriptblock]$Condition, [int]$TimeoutSec = 30, [int]$IntervalMs = 200, [string]$Description = "condition")
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
        $res = & $Condition
        if ($res) { return $res }
        Start-Sleep -Milliseconds $IntervalMs
    }
    throw "Timeout waiting for: $Description (${TimeoutSec}s)"
}

function Assert-True {
    param([bool]$Cond, [string]$Message)
    if (-not $Cond) { throw "ASSERT FAILED: $Message" }
}

function Start-TabInstance {
    param([string]$Role, [int]$Port)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = Join-Path $GameDir "TheyAreBillions.exe"
    $psi.WorkingDirectory = $GameDir
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables["TABCOOP_CONTROL_PORT"] = "$Port"
    $psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = if ([string]::IsNullOrWhiteSpace($ShotDir)) { "0" } else { "1" }
    $psi.EnvironmentVariables["TABCOOP_ROLE"] = $Role
    $psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = "TABCoopMod.$Role.log"
    $psi.EnvironmentVariables["TABCOOP_FORCE_INPUT_DELAY"] = "$InputDelay"
    if (-not [string]::IsNullOrWhiteSpace($ShotDir)) {
        $psi.EnvironmentVariables["TABCOOP_SHOT_DIR"] = $ShotDir
    }
    $psi.EnvironmentVariables.Remove("TABCOOP_TEST")
    return [System.Diagnostics.Process]::Start($psi)
}

function Both-State { return @((Try-Control 27901 "game_state"), (Try-Control 27902 "game_state")) }

function Wait-BothPaused {
    param([string]$Desc, [int]$TimeoutSec = 10)
    Wait-Until -TimeoutSec $TimeoutSec -Description $Desc -Condition {
        $s = Both-State
        return ($s[0] -and $s[1] -and $s[0].pausedBySession -and $s[1].pausedBySession)
    } | Out-Null
}

function Wait-BothRunning {
    param([string]$Desc, [int]$TimeoutSec = 10)
    Wait-Until -TimeoutSec $TimeoutSec -Description $Desc -Condition {
        $s = Both-State
        return ($s[0] -and $s[1] -and (-not $s[0].pausedBySession) -and (-not $s[1].pausedBySession))
    } | Out-Null
}

function Run-PauseResumeCycle {
    param(
        [int]$RequesterPort,
        [string]$Label,
        [bool]$ExpectCountdown,
        [string]$ShotPrefix = ""
    )
    Invoke-Control $RequesterPort "request_pause" @{ paused = $true } | Out-Null
    Wait-BothPaused -Desc "$Label both paused"
    Start-Sleep -Milliseconds 350
    $ps = Both-State
    Assert-True ($ps[0].tick -eq $ps[1].tick) "${Label}: paused tick mismatch host=$($ps[0].tick) client=$($ps[1].tick)"
    $pausedTick = $ps[0].tick

    $swResume = [System.Diagnostics.Stopwatch]::StartNew()
    Invoke-Control $RequesterPort "request_pause" @{ paused = $false } | Out-Null
    $hostCdStarts = 0
    $clientCdStarts = 0
    $prevHostCd = $false
    $prevClientCd = $false
    $shotTaken = $false
    $resumed = $false
    while ($swResume.Elapsed.TotalSeconds -lt 12) {
        $st = Try-Control 27901 "game_state"
        $cl = Try-Control 27902 "game_state"
        if ($st) {
            if ($st.countdownActive -and -not $prevHostCd) { $hostCdStarts++ }
            $prevHostCd = [bool]$st.countdownActive
        }
        if ($cl) {
            if ($cl.countdownActive -and -not $prevClientCd) { $clientCdStarts++ }
            $prevClientCd = [bool]$cl.countdownActive
        }
        if ($ExpectCountdown -and -not $shotTaken -and -not [string]::IsNullOrWhiteSpace($ShotPrefix) -and $st -and $st.countdownActive -and $cl -and $cl.countdownActive) {
            $shotTaken = $true
            Try-Control 27901 "screenshot" @{ tag = "${ShotPrefix}_host" } | Out-Null
            Try-Control 27902 "screenshot" @{ tag = "${ShotPrefix}_client" } | Out-Null
        }
        if ($st -and (-not $st.pausedBySession) -and $cl -and (-not $cl.pausedBySession)) {
            $resumed = $true
            break
        }
        Start-Sleep -Milliseconds 120
    }
    Assert-True $resumed "${Label}: still paused 12s after resume request"
    if ($ExpectCountdown) {
        Assert-True ($hostCdStarts -eq 1) "${Label}: expected hostCdStarts=1, got $hostCdStarts"
        Assert-True ($clientCdStarts -ge 1) "${Label}: expected clientCdStarts>=1 (client must see countdown!), got $clientCdStarts"
        Assert-True ($swResume.Elapsed.TotalSeconds -ge 2.3) "${Label}: expected ~3s countdown, resumed too fast in $($swResume.Elapsed.TotalSeconds)s"
    }
    else {
        Assert-True ($hostCdStarts -eq 0 -and $clientCdStarts -eq 0) "${Label}: expected instant resume (0 countdowns), got host=$hostCdStarts client=$clientCdStarts"
        Assert-True ($swResume.Elapsed.TotalSeconds -lt 2.0) "${Label}: expected instant resume (<2s), took $($swResume.Elapsed.TotalSeconds)s"
    }
    Start-Sleep -Milliseconds 1000
    $rs = Both-State
    Assert-True ($rs[0].tick -gt $pausedTick -and $rs[1].tick -gt $pausedTick) "${Label}: ticks did not advance after resume"
    Write-Host ("      {0}: paused@{1} resumed in {2:N2}s, hostCd={3}, clientCd={4}, host={5} client={6}" -f $Label, $pausedTick, $swResume.Elapsed.TotalSeconds, $hostCdStarts, $clientCdStarts, $rs[0].tick, $rs[1].tick)
}

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
foreach ($r in @("pause_host", "pause_client")) {
    Remove-Item (Join-Path $GameDir "TABCoopMod.$r.log") -Force -ErrorAction SilentlyContinue
}

$hostProc = $null
$clientProc = $null
$failed = $false
try {
    Write-Host "[1/5] Launching Host (27901) & Client (27902), InputDelay=$InputDelay, Mode=$Mode..."
    $hostProc = Start-TabInstance -Role "pause_host" -Port 27901
    Start-Sleep -Milliseconds 1500
    $clientProc = Start-TabInstance -Role "pause_client" -Port 27902

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Both mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Write-Host "[2/5] Creating loopback room..."
    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    if ($Mode -eq "MultiFaction") {
        Invoke-Control 27901 "lobby_action" @{ action = "toggle_game_mode" } | Out-Null
    }
    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null
    Wait-Until -TimeoutSec 15 -Description "2 peers connected" -Condition {
        $h = Invoke-Control 27901 "lobby_state"
        $c = Invoke-Control 27902 "lobby_state"
        return ($h.peers.Count -eq 2 -and $c.peers.Count -eq 2)
    } | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart" -Condition { (Invoke-Control 27901 "lobby_state").canStart } | Out-Null

    Write-Host "[3/5] Loading '$SaveName'..."
    Invoke-Control 27901 "lobby_action" @{ action = "load_save"; save = $SaveName } | Out-Null
    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both in synced level" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.inLevel -and -not $h.loading -and $c.inLevel -and -not $c.loading)
    } | Out-Null
    Start-Sleep -Milliseconds 1500

    # Make sure the match is running and ticking on both peers.
    $s = Both-State
    Assert-True ($s[0].resumeCountdownEnabled -eq $true -and $s[1].resumeCountdownEnabled -eq $true) "default resumeCountdownEnabled should be true on both peers (host=$($s[0].resumeCountdownEnabled), client=$($s[1].resumeCountdownEnabled))"
    if ($s[0].pausedBySession) {
        Invoke-Control 27901 "request_pause" @{ paused = $false } | Out-Null
    }
    Wait-BothRunning -Desc "initial running" -TimeoutSec 20
    $t0 = (Invoke-Control 27901 "game_state").tick
    Wait-Until -TimeoutSec 20 -Description "ticks advance" -Condition { (Invoke-Control 27901 "game_state").tick -ge ($t0 + 60) } | Out-Null

    $hostDelayLog = Select-String -Path (Join-Path $GameDir "TABCoopMod.pause_host.log") -Pattern "InputDelayTicks" -ErrorAction SilentlyContinue | Select-Object -Last 1
    Write-Host "      delay log: $($hostDelayLog.Line)"

    Write-Host "[4/6] Host pause -> 3s countdown resume (both peers see countdown) x$Cycles..."
    for ($i = 1; $i -le $Cycles; $i++) {
        $prefix = if ($i -eq 1 -and -not [string]::IsNullOrWhiteSpace($ShotDir)) { "host_resume" } else { "" }
        Run-PauseResumeCycle -RequesterPort 27901 -Label "host cycle $i" -ExpectCountdown $true -ShotPrefix $prefix
        Start-Sleep -Milliseconds 500
    }

    Write-Host "[5/6] Client pause -> 3s countdown resume (both peers see countdown) x$Cycles..."
    for ($i = 1; $i -le $Cycles; $i++) {
        $prefix = if ($i -eq 1 -and -not [string]::IsNullOrWhiteSpace($ShotDir)) { "client_resume" } else { "" }
        Run-PauseResumeCycle -RequesterPort 27902 -Label "client cycle $i" -ExpectCountdown $true -ShotPrefix $prefix
        Start-Sleep -Milliseconds 500

        Invoke-Control 27902 "request_pause" @{ paused = $true } | Out-Null
        Wait-BothPaused -Desc "client-pause/host-resume cycle $i both paused"
        Invoke-Control 27901 "request_pause" @{ paused = $false } | Out-Null
        Wait-BothRunning -Desc "client-pause/host-resume cycle $i both resumed" -TimeoutSec 14
        Start-Sleep -Milliseconds 500
    }

    Write-Host "[6/6] In-game multi-peer toggle OFF/ON sync & instant resume..."
    Invoke-Control 27902 "set_resume_countdown" @{ enabled = $false } | Out-Null
    Wait-Until -TimeoutSec 8 -Description "both peers synced resumeCountdownEnabled=false" -Condition {
        $st = Both-State
        return ($st[0] -and $st[1] -and (-not $st[0].resumeCountdownEnabled) -and (-not $st[1].resumeCountdownEnabled))
    } | Out-Null
    if (-not [string]::IsNullOrWhiteSpace($ShotDir)) {
        Start-Sleep -Milliseconds 350
        Try-Control 27901 "screenshot" @{ tag = "toggle_off_host" } | Out-Null
        Try-Control 27902 "screenshot" @{ tag = "toggle_off_client" } | Out-Null
    }

    Run-PauseResumeCycle -RequesterPort 27901 -Label "countdown-off host" -ExpectCountdown $false
    Run-PauseResumeCycle -RequesterPort 27902 -Label "countdown-off client" -ExpectCountdown $false

    Invoke-Control 27901 "set_resume_countdown" @{ enabled = $true } | Out-Null
    Wait-Until -TimeoutSec 8 -Description "both peers synced resumeCountdownEnabled=true" -Condition {
        $st = Both-State
        return ($st[0] -and $st[1] -and $st[0].resumeCountdownEnabled -and $st[1].resumeCountdownEnabled)
    } | Out-Null
    Run-PauseResumeCycle -RequesterPort 27902 -Label "countdown-restored client" -ExpectCountdown $true

    # Final state-checksum sanity: no desync warnings in either log.
    $desync = @("pause_host", "pause_client") | ForEach-Object {
        Select-String -Path (Join-Path $GameDir "TABCoopMod.$_.log") -Pattern "DESYNC|Checksum MISMATCH|StateChecksum MISMATCH" -ErrorAction SilentlyContinue
    }
    Assert-True (($desync | Measure-Object).Count -eq 0) "desync markers found in logs: $(($desync | Select-Object -First 3 | ForEach-Object { $_.Line }) -join ' | ')"

    Write-Host "PASS: pause/resume & countdown toggle verified (Mode=$Mode, InputDelay=$InputDelay)"
}
catch {
    $failed = $true
    Write-Host "FAIL: $($_.Exception.Message)" -ForegroundColor Red
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
}
if ($failed) { exit 1 } else { exit 0 }
