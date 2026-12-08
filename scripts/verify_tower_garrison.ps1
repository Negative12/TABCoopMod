param(
    [string]$GameDir = "",
    [string]$SaveName = "bench_900_mf2p_cls",
    [int]$BootTimeoutSec = 45,
    [int]$LoadTimeoutSec = 75
)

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
    param([scriptblock]$Condition, [int]$TimeoutSec = 35, [int]$IntervalMs = 300, [string]$Description = "condition")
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

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

$shotRoot = Join-Path (Get-Location) "tabcoop_shots"
foreach ($sub in @("garrison_host", "garrison_client")) {
    $dir = Join-Path $shotRoot $sub
    if (Test-Path $dir) { Remove-Item "$dir\*.png" -Force -ErrorAction SilentlyContinue }
    $logFile = Join-Path $GameDir "TABCoopMod.$sub.log"
    if (Test-Path $logFile) { Remove-Item $logFile -Force -ErrorAction SilentlyContinue }
}

$exePath = Join-Path $GameDir "TheyAreBillions.exe"
$hostProc = $null
$clientProc = $null

function Start-TabInstance {
    param([string]$Role, [int]$Port)
    $roleShotDir = Join-Path $shotRoot $Role
    New-Item -ItemType Directory -Force -Path $roleShotDir | Out-Null
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.WorkingDirectory = $GameDir
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables["TABCOOP_CONTROL_PORT"] = "$Port"
    $psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = "1"
    $psi.EnvironmentVariables["TABCOOP_ROLE"] = $Role
    $psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = "TABCoopMod.$Role.log"
    $psi.EnvironmentVariables["TABCOOP_SHOT_DIR"] = $roleShotDir
    $psi.EnvironmentVariables["TABCOOP_VERBOSE_LOG"] = "1"
    $psi.EnvironmentVariables.Remove("TABCOOP_TEST")
    return [System.Diagnostics.Process]::Start($psi)
}

try {
    Write-Host "[1/7] Launching Host (27901) & Client (27902)..."
    $hostProc = Start-TabInstance -Role "garrison_host" -Port 27901
    Start-Sleep -Milliseconds 1500
    $clientProc = Start-TabInstance -Role "garrison_client" -Port 27902

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Both mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Write-Host "[2/7] Creating MultiFaction session on '$SaveName'..."
    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "toggle_game_mode" } | Out-Null

    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null

    Wait-Until -TimeoutSec 15 -Description "Client sees 2 peers & MultiFaction" -Condition {
        $c = Invoke-Control 27902 "lobby_state"
        return ($c.peers.Count -eq 2 -and $c.coopGameMode -eq "MultiFaction")
    } | Out-Null

    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart" -Condition {
        (Invoke-Control 27901 "lobby_state").canStart
    } | Out-Null

    Invoke-Control 27901 "lobby_action" @{ action = "load_save"; save = $SaveName } | Out-Null
    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both in synced level" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.inLevel -and -not $h.loading -and $c.inLevel -and -not $c.loading)
    } | Out-Null
    Start-Sleep -Milliseconds 1200

    Invoke-Control 27901 "set_cc_invuln" @{ enabled = $true } | Out-Null
    Invoke-Control 27902 "set_cc_invuln" @{ enabled = $true } | Out-Null
    if ((Invoke-Control 27901 "game_state").paused) {
        Invoke-Control 27901 "set_paused" @{ paused = $false } | Out-Null
    }
    Invoke-Control 27901 "set_game_speed" @{ speed = 4.0 } | Out-Null
    Start-Sleep -Milliseconds 500

    Write-Host "[3/7] Placing P1 WatchTowerWood & P2 WatchTowerWood within 40 cells of P1 units..."
    $ccs = (Invoke-Control 27901 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true }).entities
    $cc1 = $ccs | Where-Object { $_.owner -eq 1 } | Select-Object -First 1
    $cc2 = $ccs | Where-Object { $_.owner -eq 2 } | Select-Object -First 1
    Assert-True ($null -ne $cc1 -and $null -ne $cc2) "Expected both CC1 (P1) and CC2 (P2)"

    $allUnits = (Invoke-Control 27901 "list_entities" @{ onlyPlayer = $true }).entities | Where-Object { $_.movable -eq $true }
    $p1Units = @($allUnits | Where-Object { $_.owner -eq 1 } | Sort-Object id)
    $p2Units = @($allUnits | Where-Object { $_.owner -eq 2 } | Sort-Object id)
    Assert-True ($p1Units.Count -ge 5 -and $p2Units.Count -ge 2) "Expected >=5 P1 units (got $($p1Units.Count)) and >=2 P2 units (got $($p2Units.Count))"

    $spot1 = Invoke-Control 27901 "find_build_spot" @{ buildingType = "ZX.Entities.WatchTowerWood"; cx = [int][Math]::Round($cc1.x); cy = [int][Math]::Round($cc1.y); sizeW = 1; sizeH = 1; maxRadius = 14 }
    Assert-True ($null -ne $spot1 -and $spot1.found) "Expected build spot for P1 WatchTowerWood near CC1"
    Invoke-Control 27901 "force_place_building" @{ buildingType = "ZX.Entities.WatchTowerWood"; playerId = 1; builderId = $cc1.id; x = $spot1.x; y = $spot1.y; sizeW = 1; sizeH = 1; fastInn = $false } | Out-Null

    # Place P2's tower between CC1 and CC2 so it is within 40 cells of P1's units!
    $midX = [int][Math]::Round(($cc1.x + $cc2.x) * 0.5)
    $midY = [int][Math]::Round(($cc1.y + $cc2.y) * 0.5)
    $spot2 = Invoke-Control 27902 "find_build_spot" @{ buildingType = "ZX.Entities.WatchTowerWood"; cx = $midX; cy = $midY; sizeW = 1; sizeH = 1; maxRadius = 18 }
    Assert-True ($null -ne $spot2 -and $spot2.found) "Expected build spot for P2 WatchTowerWood near midpoint ($midX, $midY)"
    Invoke-Control 27902 "force_place_building" @{ buildingType = "ZX.Entities.WatchTowerWood"; playerId = 2; builderId = $cc2.id; x = $spot2.x; y = $spot2.y; sizeW = 1; sizeH = 1; fastInn = $false } | Out-Null

    $towers = Wait-Until -TimeoutSec 15 -Description "Both WatchTowerWood entities spawned (owner 1 and owner 2)" -Condition {
        $ts = (Invoke-Control 27901 "list_entities" @{ typeContains = "WatchTowerWood"; onlyPlayer = $true }).entities
        $ownT = $ts | Where-Object { $_.owner -eq 1 } | Select-Object -First 1
        $allyT = $ts | Where-Object { $_.owner -eq 2 } | Select-Object -First 1
        if ($ownT -and $allyT) { return @{ Own = $ownT; Ally = $allyT } }
        return $null
    }
    $t1Id = [uint64]$towers.Own.id
    $t2Id = [uint64]$towers.Ally.id
    Write-Host "      Spawned P1 Tower id=$t1Id at ($($towers.Own.x), $($towers.Own.y)) & P2 Tower id=$t2Id at ($($towers.Ally.x), $($towers.Ally.y))"

    # Focus Host camera between the two towers for clear screenshots
    $camX = ($towers.Own.x + $towers.Ally.x) * 0.5
    $camY = ($towers.Own.y + $towers.Ally.y) * 0.5
    Invoke-Control 27901 "set_camera" @{ worldX = $camX; worldY = $camY; width = 34.0 } | Out-Null

    Write-Host "[4/7] Testing Ctrl+F (onePerEmpty=true): 1 P1 unit into P1 empty tower + 1 P1 unit into P2 empty tower..."
    $p1Ids5 = @($p1Units | Select-Object -First 5 | ForEach-Object { [uint64]$_.id })
    $gCtrl = Invoke-Control 27901 "tower_garrison" @{ onePerEmpty = $true; unitIds = $p1Ids5; radius = 45.0 }
    Write-Host "      Ctrl+F result: $($gCtrl | ConvertTo-Json -Compress)"
    Assert-True ($gCtrl.handled -eq $true -and $gCtrl.assignedOwnTowers -eq 1 -and $gCtrl.assignedAllyTowers -eq 1) "Ctrl+F must assign 1 to own empty tower and 1 to ally empty tower"

    Wait-Until -TimeoutSec 25 -Description "Both towers reach 1/4 garrisoned from Ctrl+F" -Condition {
        $s1 = Invoke-Control 27901 "get_tower_slots" @{ towerId = $t1Id }
        $s2 = Invoke-Control 27901 "get_tower_slots" @{ towerId = $t2Id }
        return ($s1.usedSlots -eq 1 -and $s2.usedSlots -eq 1)
    } | Out-Null

    Write-Host "[5/7] P2 sends 1 P2 unit into P2 tower (shared tower: 1 P1 + 1 P2), then P1 withdraws ONLY P1 unit from P2 tower..."
    $p2Unit0 = [uint64]$p2Units[0].id
    $gP2 = Invoke-Control 27902 "tower_garrison" @{ onePerEmpty = $false; unitIds = @($p2Unit0); towerIds = @($t2Id) }
    Assert-True ($gP2.totalAssigned -eq 1) "P2 unit should be assigned to P2 tower"

    Wait-Until -TimeoutSec 25 -Description "P2 tower reaches 2/4 (1 P1 + 1 P2)" -Condition {
        $s2 = Invoke-Control 27901 "get_tower_slots" @{ towerId = $t2Id }
        return ($s2.usedSlots -eq 2)
    } | Out-Null

    $uAllyOnly = Invoke-Control 27901 "tower_ungarrison" @{ towerIds = @($t2Id) }
    Write-Host "      P1 targeted ungarrison on P2 tower: $($uAllyOnly | ConvertTo-Json -Compress)"
    Assert-True ($uAllyOnly.handled -eq $true -and $uAllyOnly.extractedFromAllyTowers -eq 1 -and $uAllyOnly.extractedFromOwnTowers -eq 0) "P1 must extract strictly 1 own unit from P2 tower"

    Wait-Until -TimeoutSec 15 -Description "P2 tower drops to 1/4 with P2's unit preserved on both Host & Client" -Condition {
        $hS2 = Invoke-Control 27901 "get_tower_slots" @{ towerId = $t2Id }
        $cS2 = Invoke-Control 27902 "get_tower_slots" @{ towerId = $t2Id }
        $occH = @($hS2.slots | Where-Object { $_.occupied -eq $true })
        $occC = @($cS2.slots | Where-Object { $_.occupied -eq $true })
        return ($hS2.usedSlots -eq 1 -and $cS2.usedSlots -eq 1 -and $occH.Count -eq 1 -and $occH[0].unitOwner -eq 2 -and $occC[0].unitOwner -eq 2)
    } | Out-Null
    Write-Host "      Verified: P1 withdrew own troop from P2 tower while P2's troop remained untouched!"

    Write-Host "[6/7] Testing F two-tier priority + overflow (4 outside P1 units -> 3 fill P1 tower to 4/4, 1 overflows into P2 tower)..."
    $t1SlotsNow = Invoke-Control 27901 "get_tower_slots" @{ towerId = $t1Id }
    $insideT1Id = [uint64]($t1SlotsNow.slots | Where-Object { $_.occupied -eq $true } | Select-Object -First 1).unitId
    $outsideP1Ids = @($p1Ids5 | Where-Object { $_ -ne $insideT1Id })
    Assert-True ($outsideP1Ids.Count -eq 4) "Expected 4 outside P1 units (got $($outsideP1Ids.Count))"

    $gFill = Invoke-Control 27901 "tower_garrison" @{ onePerEmpty = $false; unitIds = $outsideP1Ids; radius = 45.0 }
    Write-Host "      F two-tier fill result: $($gFill | ConvertTo-Json -Compress)"
    Assert-True ($gFill.assignedOwnTowers -eq 3 -and $gFill.assignedAllyTowers -eq 1) "Expected 3 assigned to own tower (filling 4/4) and 1 overflow into ally tower"

    Wait-Until -TimeoutSec 25 -Description "P1 tower=4/4 and P2 tower=2/4 (1 P2 + 1 P1) on both peers" -Condition {
        $h1 = Invoke-Control 27901 "get_tower_slots" @{ towerId = $t1Id }
        $h2 = Invoke-Control 27901 "get_tower_slots" @{ towerId = $t2Id }
        $c1 = Invoke-Control 27902 "get_tower_slots" @{ towerId = $t1Id }
        $c2 = Invoke-Control 27902 "get_tower_slots" @{ towerId = $t2Id }
        return ($h1.usedSlots -eq 4 -and $c1.usedSlots -eq 4 -and $h2.usedSlots -eq 2 -and $c2.usedSlots -eq 2)
    } | Out-Null
    $shotGarrisoned = Invoke-Control 27901 "screenshot" @{ tag = "01_mf_garrisoned_own4_ally2" }
    Write-Host "      Captured garrisoned screenshot: $($shotGarrisoned.path)"

    Write-Host "[7/7] Testing area V / Alt+F ungarrison (withdraws all 5 P1 troops across P1 & P2 towers, leaving P2 troop in P2 tower)..."
    $uArea = Invoke-Control 27901 "tower_ungarrison" @{ x = $camX; y = $camY; radius = 45.0 }
    Write-Host "      Area ungarrison result: $($uArea | ConvertTo-Json -Compress)"
    Assert-True ($uArea.extractedFromOwnTowers -eq 4 -and $uArea.extractedFromAllyTowers -eq 1) "Expected 4 extracted from own tower and 1 from ally tower"

    Wait-Until -TimeoutSec 15 -Description "P1 tower=0/4 and P2 tower=1/4 (owner=2) on both Host & Client" -Condition {
        $h1 = Invoke-Control 27901 "get_tower_slots" @{ towerId = $t1Id }
        $h2 = Invoke-Control 27901 "get_tower_slots" @{ towerId = $t2Id }
        $c1 = Invoke-Control 27902 "get_tower_slots" @{ towerId = $t1Id }
        $c2 = Invoke-Control 27902 "get_tower_slots" @{ towerId = $t2Id }
        $rem = @($h2.slots | Where-Object { $_.occupied -eq $true })
        return ($h1.usedSlots -eq 0 -and $c1.usedSlots -eq 0 -and $h2.usedSlots -eq 1 -and $c2.usedSlots -eq 1 -and $rem.Count -eq 1 -and $rem[0].unitOwner -eq 2)
    } | Out-Null
    $shotUngarrisoned = Invoke-Control 27901 "screenshot" @{ tag = "02_mf_ungarrisoned_ally_intact" }
    Write-Host "      Captured ungarrisoned screenshot: $($shotUngarrisoned.path)"

    # Let simulation advance a few seconds to emit post-action StateChecksum epochs
    Start-Sleep -Seconds 4

    $hostLog = Get-Content (Join-Path $GameDir "TABCoopMod.garrison_host.log") -Raw
    $clientLog = Get-Content (Join-Path $GameDir "TABCoopMod.garrison_client.log") -Raw

    Assert-True ($hostLog -match "0 missing" -and $clientLog -match "0 missing") "Both logs must report GameBridge 0 missing"
    Assert-True ($hostLog -match "failed-tolerant=0" -and $clientLog -match "failed-tolerant=0") "Both logs must report failed-tolerant=0"
    Assert-True ($hostLog -notmatch "\[ERROR\]" -and $clientLog -notmatch "\[ERROR\]") "Logs must contain 0 [ERROR] lines"
    Assert-True ($hostLog -notmatch "StateChecksum.*MISMATCH" -and $hostLog -match "StateChecksum.*MATCH") "Host log must confirm StateChecksum MATCH with 0 MISMATCH"

    Write-Host "ALL MULTI-FACTION GARRISON & UNGARRISON VERIFICATION GATES PASSED!" -ForegroundColor Green
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
}
