param(
    [string]$GameDir = "",
    [string]$SaveName = "bench_900_mf2p_sep",
    [ValidateSet("Archon", "MultiFaction")][string]$Mode = "MultiFaction",
    [int]$InputDelay = 3,
    [string]$Chaos = "",
    [int]$Cycles = 3,
    [int]$PausedHoldMs = 2500,
    [int]$RunAfterResumeSec = 20,
    [int]$BootTimeoutSec = 60,
    [int]$LoadTimeoutSec = 120
)

# Regression/repro test for "pause -> place a building while paused -> resume -> resync" report.
# Places buildings from Host and Client while the session is paused, resumes, and then audits both
# logs for Auto-resync / HARD DESYNC / TRANSIENT STATE DRIFT / snapshot reloads.

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir

function Invoke-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{}, [int]$TimeoutMs = 15000)
    $client = New-Object System.Net.Sockets.TcpClient
    $client.ReceiveTimeout = $TimeoutMs
    $client.SendTimeout = 8000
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
    try { return Invoke-Control -Port $Port -Cmd $Cmd -Params $Params -TimeoutMs 6000 }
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

function Start-TabInstance {
    param([string]$Role, [int]$Port)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = Join-Path $GameDir "TheyAreBillions.exe"
    $psi.WorkingDirectory = $GameDir
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables["TABCOOP_CONTROL_PORT"] = "$Port"
    $psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = "0"
    $psi.EnvironmentVariables["TABCOOP_ROLE"] = $Role
    $psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = "TABCoopMod.$Role.log"
    $psi.EnvironmentVariables["TABCOOP_FORCE_INPUT_DELAY"] = "$InputDelay"
    $psi.EnvironmentVariables.Remove("TABCOOP_TEST")
    if ($Chaos) { $psi.EnvironmentVariables["TABCOOP_CHAOS"] = $Chaos } else { $psi.EnvironmentVariables.Remove("TABCOOP_CHAOS") }
    return [System.Diagnostics.Process]::Start($psi)
}

function Both-State { return @((Try-Control 27901 "game_state"), (Try-Control 27902 "game_state")) }

function Wait-BothPaused {
    param([string]$Desc, [int]$TimeoutSec = 12)
    Wait-Until -TimeoutSec $TimeoutSec -Description $Desc -Condition {
        $s = Both-State
        return ($s[0] -and $s[1] -and $s[0].pausedBySession -and $s[1].pausedBySession)
    } | Out-Null
}

function Wait-BothRunning {
    param([string]$Desc, [int]$TimeoutSec = 15)
    Wait-Until -TimeoutSec $TimeoutSec -Description $Desc -Condition {
        $s = Both-State
        return ($s[0] -and $s[1] -and (-not $s[0].pausedBySession) -and (-not $s[1].pausedBySession))
    } | Out-Null
}

function Count-Entities {
    param([int]$Port, [string]$ShortType)
    $r = Try-Control $Port "list_entities" @{ typeContains = $ShortType; onlyPlayer = $true; limit = 500 }
    if ($null -eq $r) { return -1 }
    return @($r.entities).Count
}

function Place-Paused {
    param([int]$Port, [int]$OwnerId, [string]$BuildingType = "ZX.Entities.TentHouse", [int]$SizeW = 2, [int]$SizeH = 2)
    $ccs = @((Invoke-Control $Port "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true }).entities)
    $cc = if ($Mode -eq "MultiFaction") { $ccs | Where-Object { $_.owner -eq $OwnerId } | Select-Object -First 1 } else { $ccs | Select-Object -First 1 }
    if ($null -eq $cc) { throw "No CC for owner $OwnerId on port $Port" }
    $spot = Invoke-Control $Port "find_build_spot" @{ buildingType = $BuildingType; cx = [Math]::Floor($cc.x); cy = [Math]::Floor($cc.y); sizeW = $SizeW; sizeH = $SizeH; maxRadius = 28 }
    if (-not ($spot -and $spot.found)) { throw "No build spot for $BuildingType near ($($cc.x),$($cc.y))" }
    $useW = if ($spot.PSObject.Properties["sizeW"]) { [int]$spot.sizeW } else { $SizeW }
    $useH = if ($spot.PSObject.Properties["sizeH"]) { [int]$spot.sizeH } else { $SizeH }
    Invoke-Control $Port "place_building" @{ buildingType = $BuildingType; builderId = $cc.id; x = $spot.x; y = $spot.y; sizeW = $useW; sizeH = $useH } | Out-Null
}

function Grant-Both {
    param([int]$PlayerId)
    foreach ($port in @(27901, 27902)) {
        Invoke-Control $port "test_grant_resources" @{ playerId = $PlayerId; gold = 3000; wood = 500; stone = 300; iron = 200; oil = 0; extraStorage = 300; extraWorkers = 80 } | Out-Null
    }
}

function Audit-Logs {
    param([string]$Tag)
    $bad = 0
    foreach ($r in @("pp_host", "pp_client")) {
        $lf = Join-Path $GameDir "TABCoopMod.$r.log"
        if (-not (Test-Path $lf)) { continue }
        $hits = Select-String -Path $lf -Pattern "HARD DESYNC|Auto-resync triggered|TRANSIENT STATE DRIFT|Receiving Snapshot from Host|Rejected PlaceBuilding|Requesting snapshot" -ErrorAction SilentlyContinue
        foreach ($h in $hits) {
            $bad++
            $t = $h.Line; if ($t.Length -gt 400) { $t = $t.Substring(0, 400) }
            Write-Host "      [$Tag][$r] $t"
        }
    }
    return $bad
}

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
foreach ($r in @("pp_host", "pp_client")) { Remove-Item (Join-Path $GameDir "TABCoopMod.$r.log") -Force -ErrorAction SilentlyContinue }

try {
    Write-Host "[1/5] Launching Host (27901) & Client (27902), InputDelay=$InputDelay, Mode=$Mode..."
    $null = Start-TabInstance -Role "pp_host" -Port 27901
    Start-Sleep -Milliseconds 1500
    $null = Start-TabInstance -Role "pp_client" -Port 27902
    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Both mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"; $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Write-Host "[2/5] Creating loopback room..."
    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    if ($Mode -eq "MultiFaction") { Invoke-Control 27901 "lobby_action" @{ action = "toggle_game_mode" } | Out-Null }
    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null
    Wait-Until -TimeoutSec 15 -Description "2 peers connected" -Condition {
        $h = Invoke-Control 27901 "lobby_state"; $c = Invoke-Control 27902 "lobby_state"
        return ($h.peers.Count -eq 2 -and $c.peers.Count -eq 2)
    } | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart" -Condition { (Invoke-Control 27901 "lobby_state").canStart } | Out-Null

    Write-Host "[3/5] Loading '$SaveName'..."
    Invoke-Control 27901 "lobby_action" @{ action = "load_save"; save = $SaveName } | Out-Null
    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both in synced level" -Condition {
        $h = Try-Control 27901 "lobby_state"; $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.inLevel -and -not $h.loading -and $c.inLevel -and -not $c.loading)
    } | Out-Null
    Start-Sleep -Milliseconds 1500
    $s = Both-State
    if ($s[0].pausedBySession) { Invoke-Control 27901 "request_pause" @{ paused = $false } | Out-Null }
    Wait-BothRunning -Desc "initial running" -TimeoutSec 20
    $t0 = (Invoke-Control 27901 "game_state").tick
    Wait-Until -TimeoutSec 20 -Description "ticks advance" -Condition { (Invoke-Control 27901 "game_state").tick -ge ($t0 + 90) } | Out-Null

    # Resources for both factions (applied identically on both peers while paused).
    Invoke-Control 27901 "request_pause" @{ paused = $true } | Out-Null
    Wait-BothPaused -Desc "pause for grant"
    if ($Mode -eq "MultiFaction") { Grant-Both -PlayerId 1; Grant-Both -PlayerId 2 } else { Grant-Both -PlayerId 1 }
    Invoke-Control 27901 "request_pause" @{ paused = $false } | Out-Null
    Wait-BothRunning -Desc "resume after grant"
    Start-Sleep -Milliseconds 1500
    $baselineBad = Audit-Logs "baseline"
    Write-Host "      baseline resync/desync log hits: $baselineBad"

    Write-Host "[4/5] Pause -> place while paused -> resume x$Cycles (placer alternates Client/Host)..."
    $results = @()
    for ($i = 1; $i -le $Cycles; $i++) {
        foreach ($placer in @("client", "host")) {
            $port = if ($placer -eq "client") { 27902 } else { 27901 }
            $owner = if ($placer -eq "client") { 2 } else { 1 }
            $beforeHost = Count-Entities 27901 "TentHouse"
            $beforeClient = Count-Entities 27902 "TentHouse"

            Invoke-Control 27901 "request_pause" @{ paused = $true } | Out-Null
            Wait-BothPaused -Desc "cycle $i/$placer both paused"
            Start-Sleep -Milliseconds 300
            $ps = Both-State
            $pausedTickH = $ps[0].tick; $pausedTickC = $ps[1].tick

            Place-Paused -Port $port -OwnerId $owner
            Start-Sleep -Milliseconds $PausedHoldMs
            $ms = Both-State
            $afterHost = Count-Entities 27901 "TentHouse"
            $afterClient = Count-Entities 27902 "TentHouse"
            Write-Host ("      cycle {0}/{1}: paused tick H={2} C={3} -> while paused H={4} C={5}; TentHouse H {6}->{7}, C {8}->{9}" -f $i, $placer, $pausedTickH, $pausedTickC, $ms[0].tick, $ms[1].tick, $beforeHost, $afterHost, $beforeClient, $afterClient)

            Invoke-Control 27901 "request_pause" @{ paused = $false } | Out-Null
            $resumeOk = $true
            try { Wait-BothRunning -Desc "cycle $i/$placer resume" -TimeoutSec 15 } catch { $resumeOk = $false }
            $tRes = (Try-Control 27901 "game_state").tick
            Start-Sleep -Seconds $RunAfterResumeSec
            $hs = Try-Control 27901 "game_state"; $cs = Try-Control 27902 "game_state"
            $fh = if ($Mode -eq "MultiFaction") { (Try-Control 27901 "faction_state").economyHash } else { "-" }
            $fc = if ($Mode -eq "MultiFaction") { (Try-Control 27902 "faction_state").economyHash } else { "-" }
            Write-Host ("      cycle {0}/{1}: resumeOk={2} tick@resume={3} -> H={4} C={5}, econHash H={6} C={7}" -f $i, $placer, $resumeOk, $tRes, $hs.tick, $cs.tick, $fh, $fc)
            $bad = Audit-Logs "c$i-$placer"
            $results += [pscustomobject]@{ Cycle = $i; Placer = $placer; ResumeOk = $resumeOk; LogHits = $bad; EconMatch = ($fh -eq $fc) }
        }
    }

    Write-Host "[5/5] Summary"
    $results | Format-Table -AutoSize | Out-String | Write-Host
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
}
