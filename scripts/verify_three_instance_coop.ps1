param(
    [string]$GameDir = "",
    [string]$SaveName = "bench_900_mf3p_sep",
    [string]$BackupDir = "D:\TAB_Saves_Backup\session_20261203",
    [int]$BootTimeoutSec = 55,
    [int]$LoadTimeoutSec = 135
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
$savesDir = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Saves"
$exePath = Join-Path $GameDir "TheyAreBillions.exe"

$P1Port = 27911
$P2Port = 27912
$P3Port = 27913

function Invoke-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{}, [int]$TimeoutMs = 20000)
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

function Pause-All3 {
    param([int]$TimeoutSec = 20, [string]$Reason = "All 3 peers paused")
    Invoke-Control $P1Port "set_paused" @{ paused = $true } | Out-Null
    Wait-Until -TimeoutSec $TimeoutSec -Description $Reason -Condition {
        $g1 = Try-Control $P1Port "game_state"
        $g2 = Try-Control $P2Port "game_state"
        $g3 = Try-Control $P3Port "game_state"
        return ($g1 -and $g2 -and $g3 -and $g1.paused -and $g2.paused -and $g3.paused -and ($g1.tick -eq $g2.tick) -and ($g1.tick -eq $g3.tick))
    } | Out-Null
}

function Resume-All3 {
    param([int]$TimeoutSec = 20, [string]$Reason = "All 3 peers resumed")
    Invoke-Control $P1Port "set_paused" @{ paused = $false } | Out-Null
    Wait-Until -TimeoutSec $TimeoutSec -Description $Reason -Condition {
        $g1 = Try-Control $P1Port "game_state"
        $g2 = Try-Control $P2Port "game_state"
        $g3 = Try-Control $P3Port "game_state"
        return ($g1 -and $g2 -and $g3 -and (-not $g1.paused) -and (-not $g2.paused) -and (-not $g3.paused))
    } | Out-Null
}

function Grant-ResourcesSynced3 {
    param([int]$PlayerId, [int]$Gold = 0, [int]$Wood = 0, [int]$Stone = 0, [int]$Iron = 0, [int]$Oil = 0, [int]$ExtraStorage = 0)
    $args = @{
        playerId = $PlayerId
        gold = $Gold
        wood = $Wood
        stone = $Stone
        iron = $Iron
        oil = $Oil
        extraStorage = $ExtraStorage
    }
    foreach ($pt in @($P1Port, $P2Port, $P3Port)) {
        Invoke-Control $pt "test_grant_resources" $args | Out-Null
    }
}

function Start-TabPeer {
    param(
        [string]$RoleTag,
        [int]$Port,
        [hashtable]$ExtraEnv = @{}
    )
    $shotRoot = Join-Path (Get-Location) "tabcoop_shots"
    $roleShotDir = Join-Path $shotRoot $RoleTag
    New-Item -ItemType Directory -Force -Path $roleShotDir | Out-Null

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.WorkingDirectory = $GameDir
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables["TABCOOP_CONTROL_PORT"] = "$Port"
    $psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = "0"
    $psi.EnvironmentVariables["TABCOOP_ROLE"] = $RoleTag
    $psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = "TABCoopMod.$RoleTag.log"
    $psi.EnvironmentVariables["TABCOOP_SHOT_DIR"] = $roleShotDir
    $psi.EnvironmentVariables["TABCOOP_RESYNC_MODE"] = "async_align"
    $psi.EnvironmentVariables["TABCOOP_PERF_DIAG"] = "1"
    $psi.EnvironmentVariables.Remove("TABCOOP_TEST")
    $psi.EnvironmentVariables.Remove("TABCOOP_AUTO_LOAD_SAVE")
    foreach ($k in $ExtraEnv.Keys) {
        $psi.EnvironmentVariables[$k] = "$($ExtraEnv[$k])"
    }
    return [System.Diagnostics.Process]::Start($psi)
}

# Pre-flight: backup target save outside Saves\ (Iron Rule #9)
New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null
$savFile = Join-Path $savesDir "$SaveName.zxsav"
$chkFile = Join-Path $savesDir "$SaveName.zxcheck"
Assert-True (Test-Path $savFile) "Target 3P save not found: $savFile"
Copy-Item -Path $savFile -Destination (Join-Path $BackupDir "$SaveName.zxsav") -Force
if (Test-Path $chkFile) {
    Copy-Item -Path $chkFile -Destination (Join-Path $BackupDir "$SaveName.zxcheck") -Force
}

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800

foreach ($tag in @("mf3p_p1", "mf3p_p2", "mf3p_p2_rejoin", "mf3p_p3")) {
    $lf = Join-Path $GameDir "TABCoopMod.$tag.log"
    if (Test-Path $lf) { Remove-Item $lf -Force -ErrorAction SilentlyContinue }
}

$p1Proc = $null
$p2Proc = $null
$p3Proc = $null

try {
    # =========================================================================
    # [1/6] Launch 3 heterogeneous instances & form 3-Player Virtual-LAN Room
    #   P1 (Host)   : Fast baseline
    #   P2 (Client) : Hetero CPU physics (+-1 ULP) + Network Chaos (70ms +- 12ms)
    #   P3 (Client) : Slow CPU / low FPS (75ms frame floor + 16ms extra tick)
    # =========================================================================
    Write-Host "[1/6] Launching P1 Host ($P1Port), P2 Hetero+Net Client ($P2Port), P3 Slow-CPU Client ($P3Port)..."
    $p1Proc = Start-TabPeer -RoleTag "mf3p_p1" -Port $P1Port
    Start-Sleep -Milliseconds 1400
    $p2Proc = Start-TabPeer -RoleTag "mf3p_p2" -Port $P2Port -ExtraEnv @{
        "TABCOOP_HETERO_PHYS_ULP" = "1"
        "TABCOOP_CHAOS" = "latency=65;jitter=10"
    }
    Start-Sleep -Milliseconds 1400
    $p3Proc = Start-TabPeer -RoleTag "mf3p_p3" -Port $P3Port -ExtraEnv @{
        "TABCOOP_SIM_MIN_FRAME_MS" = "75"
        "TABCOOP_SIM_EXTRA_TICK_MS" = "16"
    }

    Wait-Until -TimeoutSec $BootTimeoutSec -IntervalMs 500 -Description "All 3 instances mainMenuReady" -Condition {
        $s1 = Try-Control $P1Port "lobby_state"
        $s2 = Try-Control $P2Port "lobby_state"
        $s3 = Try-Control $P3Port "lobby_state"
        return ($s1 -and $s2 -and $s3 -and $s1.mainMenuReady -and $s2.mainMenuReady -and $s3.mainMenuReady)
    } | Out-Null

    Write-Host "[2/6] Forming 3P MultiFaction (AllBasesLost) room via host_lan/join_lan & loading '$SaveName'..."
    Invoke-Control $P1Port "open_lobby" | Out-Null
    Invoke-Control $P1Port "lobby_action" @{ action = "host_lan" } | Out-Null
    Invoke-Control $P1Port "lobby_action" @{ action = "toggle_game_mode" } | Out-Null

    Invoke-Control $P2Port "open_lobby" | Out-Null
    Invoke-Control $P2Port "lobby_action" @{ action = "join_lan" } | Out-Null

    Wait-Until -TimeoutSec 15 -Description "P2 joined Slot 2" -Condition {
        $s1 = Invoke-Control $P1Port "lobby_state"
        return ($s1.peers.Count -eq 2)
    } | Out-Null

    Invoke-Control $P3Port "open_lobby" | Out-Null
    Invoke-Control $P3Port "lobby_action" @{ action = "join_lan" } | Out-Null

    Wait-Until -TimeoutSec 15 -Description "All 3 peers connected in MultiFaction AllBasesLost lobby" -Condition {
        $s1 = Invoke-Control $P1Port "lobby_state"
        $s2 = Invoke-Control $P2Port "lobby_state"
        $s3 = Invoke-Control $P3Port "lobby_state"
        return ($s1.peers.Count -eq 3 -and $s2.peers.Count -eq 3 -and $s3.peers.Count -eq 3 `
            -and $s2.coopGameMode -eq "MultiFaction" -and $s3.coopGameMode -eq "MultiFaction" `
            -and $s2.defeatRule -eq "AllBasesLost" -and $s3.defeatRule -eq "AllBasesLost")
    } | Out-Null

    # Verify ready gate requires BOTH P2 and P3
    Invoke-Control $P2Port "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Start-Sleep -Milliseconds 500
    $s1HalfReady = Invoke-Control $P1Port "lobby_state"
    Assert-True (-not $s1HalfReady.canStart) "Host canStart must stay FALSE when only P2 is ready and P3 is unready"

    Invoke-Control $P3Port "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart=TRUE after both P2 and P3 ready" -Condition {
        (Invoke-Control $P1Port "lobby_state").canStart
    } | Out-Null

    Invoke-Control $P1Port "lobby_action" @{ action = "load_save"; save = $SaveName } | Out-Null

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "All 3 instances enter synced level" -Condition {
        $s1 = Try-Control $P1Port "lobby_state"
        $s2 = Try-Control $P2Port "lobby_state"
        $s3 = Try-Control $P3Port "lobby_state"
        return ($s1 -and $s2 -and $s3 `
            -and $s1.inLevel -and (-not $s1.loading) `
            -and $s2.inLevel -and (-not $s2.loading) `
            -and $s3.inLevel -and (-not $s3.loading))
    } | Out-Null
    Start-Sleep -Milliseconds 1500

    # Verify slot assignments & 3 CommandCenters
    $ls1 = Invoke-Control $P1Port "lobby_state"
    $ls2 = Invoke-Control $P2Port "lobby_state"
    $ls3 = Invoke-Control $P3Port "lobby_state"
    Write-Host ("      Slots: P1=({0}/{1}) P2=({2}/{3}) P3=({4}/{5}) | PeerLinks on Host: {6}" -f `
        $ls1.localPlayerId, $ls1.localFactionSlot, `
        $ls2.localPlayerId, $ls2.localFactionSlot, `
        $ls3.localPlayerId, $ls3.localFactionSlot, `
        ($ls1.peerLinks | ConvertTo-Json -Compress))
    Assert-True ($ls1.localFactionSlot -eq 1 -and $ls2.localFactionSlot -eq 2 -and $ls3.localFactionSlot -eq 3) "Expected FactionSlots 1, 2, 3"

    $ccs = (Invoke-Control $P1Port "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true; limit = 20 }).entities
    $cc1 = $ccs | Where-Object { $_.owner -eq 1 } | Select-Object -First 1
    $cc2 = $ccs | Where-Object { $_.owner -eq 2 } | Select-Object -First 1
    $cc3 = $ccs | Where-Object { $_.owner -eq 3 } | Select-Object -First 1
    Assert-True ($null -ne $cc1 -and $null -ne $cc2 -and $null -ne $cc3) "All 3 CommandCenters (owners 1, 2, 3) must exist"

    # =========================================================================
    # [3/6] Cross-Peer Bottleneck Competition + Active P2 Hetero-ULP Unit Micro
    #       + 2-Hop Triangle Convergence (P2 -> AsyncReverseAlign -> P1 -> P3)
    # =========================================================================
    Write-Host "[3/6] Running 3-peer cross-bottleneck & 2-hop hetero-ULP unit movement stress (~18s)..."

    $p2Units = @((Invoke-Control $P2Port "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 60 }).entities | Where-Object { $_.owner -eq 2 } | Select-Object -First 6)
    if ($p2Units.Count -eq 0) {
        $p2Units = @((Invoke-Control $P2Port "list_entities" @{ typeContains = "Soldier"; onlyPlayer = $true; limit = 60 }).entities | Where-Object { $_.owner -eq 2 } | Select-Object -First 6)
    }
    $p3Units = @((Invoke-Control $P3Port "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 60 }).entities | Where-Object { $_.owner -eq 3 } | Select-Object -First 6)
    if ($p3Units.Count -eq 0) {
        $p3Units = @((Invoke-Control $P3Port "list_entities" @{ typeContains = "Soldier"; onlyPlayer = $true; limit = 60 }).entities | Where-Object { $_.owner -eq 3 } | Select-Object -First 6)
    }
    Assert-True ($p2Units.Count -ge 1 -and $p3Units.Count -ge 1) "Both P2 and P3 must own mobile combat units on '$SaveName'"

    $p2Ids = @($p2Units | ForEach-Object { [uint64]$_.id })
    $p3Ids = @($p3Units | ForEach-Object { [uint64]$_.id })
    $p2BaseX = [double]$p2Units[0].x
    $p2BaseY = [double]$p2Units[0].y
    $p3BaseX = [double]$p3Units[0].x
    $p3BaseY = [double]$p3Units[0].y

    $gStart = Invoke-Control $P1Port "game_state"
    $offsets = @(
        @( 3.0,  2.0),
        @(-2.5,  3.0),
        @( 2.5, -2.5),
        @(-3.0, -2.0),
        @( 1.5,  2.5),
        @( 0.0,  0.0)
    )
    for ($round = 0; $round -lt $offsets.Count; $round++) {
        $dx = [double]$offsets[$round][0]
        $dy = [double]$offsets[$round][1]
        Invoke-Control $P2Port "move_units" @{ ids = $p2Ids; x = ($p2BaseX + $dx); y = ($p2BaseY + $dy) } | Out-Null
        Invoke-Control $P3Port "move_units" @{ ids = $p3Ids; x = ($p3BaseX - $dx); y = ($p3BaseY + $dy) } | Out-Null
        Try-Control $P2Port "set_camera" @{ x = ($cc2.x + $dx); y = ($cc2.y + $dy) } | Out-Null
        Try-Control $P3Port "set_camera" @{ x = ($cc3.x - $dx); y = ($cc3.y + $dy) } | Out-Null
        Start-Sleep -Milliseconds 2800

        $g1 = Invoke-Control $P1Port "game_state"
        $g2 = Invoke-Control $P2Port "game_state"
        $g3 = Invoke-Control $P3Port "game_state"
        $lsNow = Invoke-Control $P1Port "lobby_state"
        Write-Host ("      [Round {0}/6] tick=({1},{2},{3}) tps=({4},{5},{6}) delay={7}t bottleneck='{8}' p1Phys={9}ms p3Frame={10}ms" -f `
            ($round + 1), $g1.tick, $g2.tick, $g3.tick, $g1.tps, $g2.tps, $g3.tps, `
            $lsNow.inputDelayTicks, $g1.tpsBottleneck, $g1.avgPhysMs, $g3.avgFrameMs)
    }

    # Let post-order ReverseAlign (P2->P1) + PosDriftSync (P1->P3) epochs settle once movement finishes
    Start-Sleep -Milliseconds 6000
    $lsAfterStress = Invoke-Control $P1Port "lobby_state"
    $gEndStress = Invoke-Control $P1Port "game_state"
    $ticksAdvanced = [int]$gEndStress.tick - [int]$gStart.tick
    Write-Host ("      Ticks advanced={0}, Host inputDelayTicks={1}, peerLinks={2}" -f `
        $ticksAdvanced, $lsAfterStress.inputDelayTicks, ($lsAfterStress.peerLinks | ConvertTo-Json -Compress))
    Assert-True ($ticksAdvanced -ge 280) "Expected >= 280 ticks advanced under 3P stress (got $ticksAdvanced)"
    Assert-True ([int]$lsAfterStress.inputDelayTicks -ge 2) "Expected adaptive inputDelayTicks >= 2 from P2 65ms Chaos latency (got $($lsAfterStress.inputDelayTicks))"

    Pause-All3 -Reason "Paused after 3P hetero-ULP movement stress"
    $u1 = (Invoke-Control $P1Port "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 80 }).entities | Where-Object { $_.id -eq $p2Ids[0] } | Select-Object -First 1
    $u2 = (Invoke-Control $P2Port "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 80 }).entities | Where-Object { $_.id -eq $p2Ids[0] } | Select-Object -First 1
    $u3 = (Invoke-Control $P3Port "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 80 }).entities | Where-Object { $_.id -eq $p2Ids[0] } | Select-Object -First 1
    if ($u1 -and $u2 -and $u3) {
        $d12 = [Math]::Sqrt([Math]::Pow([double]$u1.x - [double]$u2.x, 2) + [Math]::Pow([double]$u1.y - [double]$u2.y, 2))
        $d13 = [Math]::Sqrt([Math]::Pow([double]$u1.x - [double]$u3.x, 2) + [Math]::Pow([double]$u1.y - [double]$u3.y, 2))
        $d23 = [Math]::Sqrt([Math]::Pow([double]$u2.x - [double]$u3.x, 2) + [Math]::Pow([double]$u2.y - [double]$u3.y, 2))
        Write-Host ("      2-Hop Unit #{0} Pos: P1=({1:F3},{2:F3}) P2=({3:F3},{4:F3}) P3=({5:F3},{6:F3}) | d12={7:F4} d13={8:F4} d23={9:F4}" -f `
            $p2Ids[0], $u1.x, $u1.y, $u2.x, $u2.y, $u3.x, $u3.y, $d12, $d13, $d23)
        Assert-True ($d12 -lt 1.25 -and $d13 -lt 1.25 -and $d23 -lt 1.5) "2-hop triangle unit drift exceeded bound (d12=$d12, d13=$d13, d23=$d23)"
    }

    # =========================================================================
    # [4/6] Cross-Client P2 <-> P3 Economy Transfer & 3-Way Wonder Crowdfund
    # =========================================================================
    Write-Host "[4/6] Testing cross-client P2 <-> P3 Market resource transfer & 3-way Wonder crowdfund..."
    Grant-ResourcesSynced3 -PlayerId 1 -Gold 4000 -Wood 200 -Stone 150 -Iron 100 -Oil 50 -ExtraStorage 500
    Grant-ResourcesSynced3 -PlayerId 2 -Gold 4000 -Wood 200 -Stone 150 -Iron 100 -Oil 50 -ExtraStorage 500
    Grant-ResourcesSynced3 -PlayerId 3 -Gold 4000 -Wood 200 -Stone 150 -Iron 100 -Oil 50 -ExtraStorage 500

    $fsPre = Invoke-Control $P1Port "faction_state"
    $fsPre2 = Invoke-Control $P2Port "faction_state"
    $fsPre3 = Invoke-Control $P3Port "faction_state"
    Assert-True ($fsPre.economyHash -eq $fsPre2.economyHash -and $fsPre.economyHash -eq $fsPre3.economyHash) `
        "Pre-transfer economyHash mismatch ($($fsPre.economyHash) / $($fsPre2.economyHash) / $($fsPre3.economyHash))"

    Resume-All3 -Reason "Resumed for cross-client Market & Wonder commands"

    if (-not $fsPre.hasAnyAliveMarket) {
        $spot = Invoke-Control $P1Port "find_build_spot" @{ buildingType = "ZX.Entities.Market"; cx = [Math]::Floor($cc1.x); cy = [Math]::Floor($cc1.y); sizeW = 3; sizeH = 3; maxRadius = 40 }
        Assert-True ($spot -and $spot.found) "Could not find build spot for instant test Market near CC1"
        Invoke-Control $P1Port "force_place_building" @{
            buildingType = "ZX.Entities.Market"
            builderId = [uint64]$cc1.id
            playerId = 1
            x = $spot.x
            y = $spot.y
            sizeW = $spot.sizeW
            sizeH = $spot.sizeH
            fastInn = $true
        } | Out-Null
        Wait-Until -TimeoutSec 12 -Description "Alive Market synchronized on all 3 peers" -Condition {
            $f1 = Invoke-Control $P1Port "faction_state"
            $f2 = Invoke-Control $P2Port "faction_state"
            $f3 = Invoke-Control $P3Port "faction_state"
            return ($f1.hasAnyAliveMarket -and $f2.hasAnyAliveMarket -and $f3.hasAnyAliveMarket)
        } | Out-Null
    }

    Pause-All3 -Reason "Paused to snapshot P2/P3 stock before P2->P3 transfer"
    $fsBase = Invoke-Control $P1Port "faction_state"
    $p3GoldBefore = [int](($fsBase.players | Where-Object { $_.playerId -eq 3 }).gold)
    $p2WoodBefore = [int](($fsBase.players | Where-Object { $_.playerId -eq 2 }).wood)
    Resume-All3 -Reason "Resumed to execute P2->P3 Gold & P3->P2 Wood transfers"

    # P2 sends 500 Gold directly to P3; P3 sends 50 Wood directly to P2
    Invoke-Control $P2Port "transfer_resource" @{ toPlayer = 3; resource = "Gold"; amount = 500 } | Out-Null
    Invoke-Control $P3Port "transfer_resource" @{ toPlayer = 2; resource = "Wood"; amount = 50 } | Out-Null

    # Also test 3-way Wonder status & contributions if any workshop wonder is available
    $ws0 = Invoke-Control $P1Port "wonder_status"
    $availWonder = $ws0.wonders | Where-Object { $_.hasRequiredWorkshop -and ($_.phase -eq "ResearchFunding" -or $_.phase -eq "BuildFunding") } | Select-Object -First 1
    if ($null -ne $availWonder) {
        $wKind = $availWonder.kind
        Write-Host "      3-way WonderContribute into '$wKind' ($($availWonder.phase)) from P1, P2, P3..."
        Invoke-Control $P1Port "wonder_contribute" @{ wonder = $wKind; resource = "Gold"; amount = 100 } | Out-Null
        Invoke-Control $P2Port "wonder_contribute" @{ wonder = $wKind; resource = "Gold"; amount = 100 } | Out-Null
        Invoke-Control $P3Port "wonder_contribute" @{ wonder = $wKind; resource = "Gold"; amount = 100 } | Out-Null
    }

    Start-Sleep -Milliseconds 1800
    Pause-All3 -Reason "Paused after P2<->P3 transfers"

    $fAfter1 = Invoke-Control $P1Port "faction_state"
    $fAfter2 = Invoke-Control $P2Port "faction_state"
    $fAfter3 = Invoke-Control $P3Port "faction_state"
    $wAfter1 = Invoke-Control $P1Port "wonder_status"
    $wAfter2 = Invoke-Control $P2Port "wonder_status"
    $wAfter3 = Invoke-Control $P3Port "wonder_status"

    $p3GoldAfter = [int](($fAfter3.players | Where-Object { $_.playerId -eq 3 }).gold)
    $p2WoodAfter = [int](($fAfter2.players | Where-Object { $_.playerId -eq 2 }).wood)
    Write-Host ("      P2->P3 Gold: {0} -> {1} | P3->P2 Wood: {2} -> {3} | economyHash=({4},{5},{6}) | wonderHash=({7},{8},{9})" -f `
        $p3GoldBefore, $p3GoldAfter, $p2WoodBefore, $p2WoodAfter, `
        $fAfter1.economyHash, $fAfter2.economyHash, $fAfter3.economyHash, `
        $wAfter1.wonderHash, $wAfter2.wonderHash, $wAfter3.wonderHash)

    Assert-True ($p3GoldAfter -gt $p3GoldBefore) "P3 Gold must increase after P2->P3 transfer ($p3GoldBefore -> $p3GoldAfter)"
    Assert-True ($p2WoodAfter -gt $p2WoodBefore) "P2 Wood must increase after P3->P2 transfer ($p2WoodBefore -> $p2WoodAfter)"
    Assert-True ($fAfter1.economyHash -eq $fAfter2.economyHash -and $fAfter1.economyHash -eq $fAfter3.economyHash) "3-peer economyHash must match after cross-client transfers"
    Assert-True ($wAfter1.wonderHash -eq $wAfter2.wonderHash -and $wAfter1.wonderHash -eq $wAfter3.wonderHash) "3-peer wonderHash must match"

    Resume-All3 -Reason "Resumed before 3-peer manual in-level reload"

    # =========================================================================
    # [5/6] 3-Peer Asymmetric In-Level Manual Reload (request_resync)
    # =========================================================================
    Write-Host "[5/6] Triggering 3-peer in-level manual reload (request_resync) & verifying dual-client barrier + post-reload sync..."
    $resyncResp = Invoke-Control $P1Port "lobby_action" @{ action = "request_resync" }
    Assert-True ($resyncResp.ok) "request_resync must return ok=true on Host"

    Start-Sleep -Milliseconds 1200
    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "All 3 peers finish manual snapshot reload & resume" -Condition {
        $s1 = Try-Control $P1Port "lobby_state"
        $s2 = Try-Control $P2Port "lobby_state"
        $s3 = Try-Control $P3Port "lobby_state"
        $g1 = Try-Control $P1Port "game_state"
        return ($s1 -and $s2 -and $s3 -and $g1 `
            -and $s1.inLevel -and (-not $s1.loading) -and ($s1.roomPhase -eq "InGame") `
            -and $s2.inLevel -and (-not $s2.loading) -and ($s2.roomPhase -eq "InGame") `
            -and $s3.inLevel -and (-not $s3.loading) -and ($s3.roomPhase -eq "InGame") `
            -and (-not $g1.pausedBySession))
    } | Out-Null

    $tickPostReload0 = (Invoke-Control $P1Port "game_state").tick
    Start-Sleep -Milliseconds 4500
    $tickPostReload1 = (Invoke-Control $P1Port "game_state").tick
    Write-Host ("      Post-reload ticks advanced: {0} -> {1}" -f $tickPostReload0, $tickPostReload1)
    Assert-True ([int]$tickPostReload1 -gt [int]$tickPostReload0 + 40) "Simulation must advance cleanly across all 3 peers after manual reload"

    # =========================================================================
    # [6/6] Middle-Slot (P2) Disconnect -> Non-Contiguous [P1,P3] Play ->
    #       P2 LateJoin Reconnect into Slot 2 -> Single-Base Exile (AllBasesLost)
    # =========================================================================
    Write-Host "[6/6] Killing middle-slot P2 -> verifying [P1, P3] survival -> P2 LateJoin reconnect -> P2 single-base Exile..."
    if ($p2Proc -and -not $p2Proc.HasExited) {
        $p2Proc.Kill()
        $p2Proc.WaitForExit(5000) | Out-Null
    }

    Wait-Until -TimeoutSec 15 -Description "P1 and P3 detect P2 (Slot 2) disconnect" -Condition {
        $s1 = Try-Control $P1Port "lobby_state"
        $s3 = Try-Control $P3Port "lobby_state"
        return ($s1 -and $s3 -and $s1.hasDisconnectAlert -and $s3.hasDisconnectAlert -and $s1.disconnectAlertSlot -eq 2)
    } | Out-Null

    $tDisc0 = (Invoke-Control $P1Port "game_state").tick
    Start-Sleep -Milliseconds 3000
    $tDisc1 = (Invoke-Control $P1Port "game_state").tick
    $tDisc3 = (Invoke-Control $P3Port "game_state").tick
    Write-Host ("      Non-contiguous [P1, P3] live ticks while P2 offline: P1={0}->{1}, P3={2}" -f $tDisc0, $tDisc1, $tDisc3)
    Assert-True ([int]$tDisc1 -gt [int]$tDisc0 + 30) "P1 + P3 (non-contiguous IDs 1 & 3) must keep advancing smoothly while P2 is disconnected"

    # Relaunch P2 and LateJoin back into Slot 2 while P1 & P3 are in-game!
    $p2Proc = Start-TabPeer -RoleTag "mf3p_p2_rejoin" -Port $P2Port
    Wait-Until -TimeoutSec $BootTimeoutSec -IntervalMs 500 -Description "Relaunched P2 mainMenuReady" -Condition {
        $s2 = Try-Control $P2Port "lobby_state"
        return ($s2 -and $s2.mainMenuReady)
    } | Out-Null

    Invoke-Control $P2Port "open_lobby" | Out-Null
    Invoke-Control $P2Port "lobby_action" @{ action = "join_lan" } | Out-Null

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "P2 LateJoin restores Slot 2 & all 3 peers resume InGame" -Condition {
        $s1 = Try-Control $P1Port "lobby_state"
        $s2 = Try-Control $P2Port "lobby_state"
        $s3 = Try-Control $P3Port "lobby_state"
        $g1 = Try-Control $P1Port "game_state"
        return ($s1 -and $s2 -and $s3 -and $g1 `
            -and $s1.peers.Count -eq 3 `
            -and $s2.inLevel -and (-not $s2.loading) -and ($s2.roomPhase -eq "InGame") -and ($s2.localFactionSlot -eq 2) `
            -and $s3.inLevel -and (-not $s3.loading) -and ($s3.roomPhase -eq "InGame") -and ($s3.localFactionSlot -eq 3) `
            -and (-not $s1.hasDisconnectAlert) -and (-not $g1.pausedBySession))
    } | Out-Null
    Start-Sleep -Milliseconds 2000

    Pause-All3 -Reason "Paused after P2 LateJoin to verify 3-peer economyHash & test single-base Exile"
    $fRe1 = Invoke-Control $P1Port "faction_state"
    $fRe2 = Invoke-Control $P2Port "faction_state"
    $fRe3 = Invoke-Control $P3Port "faction_state"
    Write-Host ("      Post-LateJoin economyHash: P1={0} P2={1} P3={2}" -f $fRe1.economyHash, $fRe2.economyHash, $fRe3.economyHash)
    Assert-True ($fRe1.economyHash -eq $fRe2.economyHash -and $fRe1.economyHash -eq $fRe3.economyHash) "3-peer economyHash must match after P2 LateJoin"

    # Re-query CC2 id after reload and trigger synchronized CC2 destruction across all 3 peers -> verify P2 exiled while P1 & P3 continue!
    $ccsNow = (Invoke-Control $P1Port "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true; limit = 20 }).entities
    $cc2Now = $ccsNow | Where-Object { $_.owner -eq 2 } | Select-Object -First 1
    Assert-True ($null -ne $cc2Now) "CC2 must still exist after P2 LateJoin"
    foreach ($pt in @($P1Port, $P2Port, $P3Port)) {
        Invoke-Control $pt "set_cc_invuln" @{ enabled = $false; persistInSave = $false } | Out-Null
        Invoke-Control $pt "lobby_action" @{ action = "test_kill_entity"; entityId = [uint64]$cc2Now.id } | Out-Null
    }
    Resume-All3 -Reason "Resumed to process CC2 destruction & P2 Exile handover"

    Wait-Until -TimeoutSec 12 -Description "P2 enters Exile while CC1 & CC3 keep match alive (aliveCommandCenters == 2)" -Condition {
        $g1 = Invoke-Control $P1Port "game_state"
        $g2 = Invoke-Control $P2Port "game_state"
        $g3 = Invoke-Control $P3Port "game_state"
        $f2 = Invoke-Control $P2Port "faction_state"
        $p2Ex = ($f2.players | Where-Object { $_.playerId -eq 2 }).exiled
        return ($g1.aliveCommandCenters -eq 2 -and $g2.aliveCommandCenters -eq 2 -and $g3.aliveCommandCenters -eq 2 `
            -and $p2Ex -and (-not $g1.levelEnded) -and (-not $g2.levelEnded) -and (-not $g3.levelEnded))
    } | Out-Null

    Write-Host "=== ALL 3-INSTANCE CO-OP SCENARIOS PASSED ==="
}
finally {
    foreach ($p in @($p1Proc, $p2Proc, $p3Proc)) {
        if ($p -and -not $p.HasExited) { try { $p.Kill() } catch {} }
    }
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600

    # Ensure original 3P benchmark save is untouched / restored from backup
    $bakSav = Join-Path $BackupDir "$SaveName.zxsav"
    $bakChk = Join-Path $BackupDir "$SaveName.zxcheck"
    if ((Test-Path $bakSav) -and -not (Test-Path $savFile)) {
        Copy-Item -Path $bakSav -Destination $savFile -Force
        if (Test-Path $bakChk) { Copy-Item -Path $bakChk -Destination $chkFile -Force }
        Write-Host "[Restore] Restored $SaveName from $BackupDir"
    }

    foreach ($tag in @("mf3p_p1", "mf3p_p2", "mf3p_p2_rejoin", "mf3p_p3")) {
        $lf = Join-Path $GameDir "TABCoopMod.$tag.log"
        if (Test-Path $lf) {
            Write-Host "`n--- TABCoopMod.$tag.log key lines ---"
            Select-String -Path $lf -Pattern "ALL BINDINGS|Classes OK|ERROR|Exception|Auto-resync triggered|AsyncReverseAlign|PosDriftStats|DirectFastPath.*Cutover|LateJoin|SnapshotLoadedAck|EXILED" | Select-Object -First 28 | ForEach-Object { Write-Host $_.Line }
        }
    }
}
