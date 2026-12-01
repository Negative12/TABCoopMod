# run_hetero_concurrent_ops.ps1
# Tier 2: Multi-Faction concurrent same-tick command storm under full Heterogeneous CPU/FPU/FPS/Jank + ChaosTransport.
# Simultaneously drives P1 (Host:27901) and P2 (Client:27902) through building placement/destruction,
# barracks queue/cancel, combat squad micro, resource transfers, and wonder crowdfunding.

param(
    [string]$SaveName = "bench_900_mf2p_sep",
    [string]$Chaos = "latency=85;jitter=30;loss=0.02;seed=202612",
    [int]$Rounds = 6,
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
$exePath = Join-Path $GameDir "TheyAreBillions.exe"
if (-not (Test-Path $exePath)) { Write-Error "Game exe not found: $exePath"; exit 2 }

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
    try { return Invoke-Control -Port $Port -Cmd $Cmd -Params $Params -TimeoutMs 8000 }
    catch { return $null }
}

function Wait-Until {
    param([scriptblock]$Condition, [int]$TimeoutSec = 60, [int]$IntervalMs = 350, [string]$Description = "condition")
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
        $res = & $Condition
        if ($res) { return $res }
        Start-Sleep -Milliseconds $IntervalMs
    }
    throw "Timeout waiting for: $Description (${TimeoutSec}s)"
}

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

$hostLog = Join-Path $GameDir "TABCoopMod.tier2_ops_host.log"
$clientLog = Join-Path $GameDir "TABCoopMod.tier2_ops_client.log"
Remove-Item $hostLog, $clientLog -Force -ErrorAction SilentlyContinue

$logicalCores = [Environment]::ProcessorCount
$hostMask = if ($logicalCores -ge 8) { 0x0F } else { 0 }
$clientMask = if ($logicalCores -ge 8) { (3 -shl ($logicalCores - 2)) } else { 0 }

function Start-Peer {
    param([string]$RoleName, [int]$Port, [bool]$IsHeteroClient, [int]$Affinity)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.WorkingDirectory = $GameDir
    $psi.UseShellExecute = $false
    foreach ($k in @(
        "TABCOOP_TEST", "COMPlus_EnableAVX", "COMPlus_EnableAVX2", "COMPlus_EnableFMA", "COMPlus_EnableSSE41",
        "TABCOOP_HETERO_PHYS_ULP", "TABCOOP_HETERO_MXCSR", "TABCOOP_SIM_MIN_FRAME_MS",
        "TABCOOP_SIM_EXTRA_TICK_MS", "TABCOOP_SIM_JANK_SPIKE", "TABCOOP_PARALLEL_WORKERS"
    )) {
        $psi.EnvironmentVariables.Remove($k)
    }

    $psi.EnvironmentVariables["TABCOOP_CONTROL_PORT"] = "$Port"
    $psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = "0"
    $psi.EnvironmentVariables["TABCOOP_ROLE"] = $RoleName
    $psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = "TABCoopMod.$RoleName.log"
    $psi.EnvironmentVariables["TABCOOP_CHAOS"] = $Chaos
    $psi.EnvironmentVariables["TABCOOP_PERF_DIAG"] = "1"
    $psi.EnvironmentVariables["TABCOOP_VERBOSE_LOG"] = "1"
    $psi.EnvironmentVariables["TABCOOP_CC_INVULN"] = "1"

    if ($IsHeteroClient) {
        $psi.EnvironmentVariables["COMPlus_EnableAVX"] = "0"
        $psi.EnvironmentVariables["COMPlus_EnableAVX2"] = "0"
        $psi.EnvironmentVariables["COMPlus_EnableFMA"] = "0"
        $psi.EnvironmentVariables["COMPlus_EnableSSE41"] = "0"
        $psi.EnvironmentVariables["TABCOOP_PARALLEL_WORKERS"] = "1"
        $psi.EnvironmentVariables["TABCOOP_HETERO_PHYS_ULP"] = "2"
        $psi.EnvironmentVariables["TABCOOP_HETERO_MXCSR"] = "ftz"
        $psi.EnvironmentVariables["TABCOOP_SIM_MIN_FRAME_MS"] = "55"
        $psi.EnvironmentVariables["TABCOOP_SIM_EXTRA_TICK_MS"] = "12"
        $psi.EnvironmentVariables["TABCOOP_SIM_JANK_SPIKE"] = "140:2800"
    } else {
        $psi.EnvironmentVariables["TABCOOP_PARALLEL_WORKERS"] = "4"
    }

    $p = [System.Diagnostics.Process]::Start($psi)
    if ($Affinity -gt 0) {
        try { $p.ProcessorAffinity = [IntPtr]$Affinity } catch { }
    }
    return $p
}

try {
    Write-Host "[Tier2] Launching Host (27901)..."
    $hProc = Start-Peer -RoleName "tier2_ops_host" -Port 27901 -IsHeteroClient $false -Affinity 0
    Wait-Until -TimeoutSec 60 -Description "Host mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"
        return ($h -and $h.mainMenuReady)
    } | Out-Null

    Write-Host "[Tier2] Launching Hetero Client (27902)..."
    $cProc = Start-Peer -RoleName "tier2_ops_client" -Port 27902 -IsHeteroClient $true -Affinity 0
    Wait-Until -TimeoutSec 60 -Description "Client mainMenuReady" -Condition {
        $c = Try-Control 27902 "lobby_state"
        return ($c -and $c.mainMenuReady)
    } | Out-Null

    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    if ((Invoke-Control 27901 "lobby_state").coopGameMode -ne "MultiFaction") {
        Invoke-Control 27901 "lobby_action" @{ action = "toggle_game_mode" } | Out-Null
    }

    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null
    Wait-Until -TimeoutSec 20 -Description "Client joined MultiFaction lobby" -Condition {
        $c = Try-Control 27902 "lobby_state"
        return ($c -and $c.peers.Count -eq 2 -and $c.coopGameMode -eq "MultiFaction")
    } | Out-Null

    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart" -Condition { (Invoke-Control 27901 "lobby_state").canStart } | Out-Null

    Write-Host "[Tier2] Loading MultiFaction save '$SaveName'..."
    Invoke-Control 27901 "lobby_action" @{ action = "load_save"; save = $SaveName } | Out-Null

    Wait-Until -TimeoutSec 150 -IntervalMs 500 -Description "Both entered synced level" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.inLevel -and -not $h.loading -and $c.inLevel -and -not $c.loading)
    } | Out-Null
    if ($hostMask -gt 0) { try { $hProc.ProcessorAffinity = [IntPtr]$hostMask } catch { } }
    if ($clientMask -gt 0) { try { $cProc.ProcessorAffinity = [IntPtr]$clientMask } catch { } }
    Start-Sleep -Milliseconds 1200

    # Synchronously grant ample resources to both factions while paused so we can hammer build/train/wonder/trade
    Invoke-Control 27901 "set_paused" @{ paused = $true } | Out-Null
    Wait-Until -TimeoutSec 20 -Description "Paused both peers" -Condition {
        $gh = Try-Control 27901 "game_state"
        $gc = Try-Control 27902 "game_state"
        return ($gh -and $gc -and $gh.paused -and $gc.paused)
    } | Out-Null

    foreach ($playerId in @(1, 2)) {
        Invoke-Control 27901 "test_grant_resources" @{ playerId = $playerId; gold = 15000; wood = 400; stone = 400; iron = 400; oil = 200; extraStorage = 20000; extraWorkers = 80; extraColonists = 400 } | Out-Null
        Invoke-Control 27902 "test_grant_resources" @{ playerId = $playerId; gold = 15000; wood = 400; stone = 400; iron = 400; oil = 200; extraStorage = 20000; extraWorkers = 80; extraColonists = 400 } | Out-Null
    }

    $ccs = (Invoke-Control 27901 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true }).entities
    $cc1 = $ccs | Where-Object { $_.owner -eq 1 } | Select-Object -First 1
    $cc2 = $ccs | Where-Object { $_.owner -eq 2 } | Select-Object -First 1
    Write-Host "[Tier2] CC1=($($cc1.x),$($cc1.y)) id=$($cc1.id) | CC2=($($cc2.x),$($cc2.y)) id=$($cc2.id)"

    # Ensure each player has a SoldiersCenter + shared WoodWorkshop & Market so train/cancel, trade, and wonder crowdfunding all execute live
    $sc1Spot = Invoke-Control 27901 "find_build_spot" @{ buildingType = "ZX.Entities.SoldiersCenter"; cx = [int]$cc1.x; cy = [int]$cc1.y; sizeW = 3; sizeH = 3; maxRadius = 28 }
    $sc2Spot = Invoke-Control 27902 "find_build_spot" @{ buildingType = "ZX.Entities.SoldiersCenter"; cx = [int]$cc2.x; cy = [int]$cc2.y; sizeW = 3; sizeH = 3; maxRadius = 28 }

    Invoke-Control 27901 "set_paused" @{ paused = $false } | Out-Null
    Wait-Until -TimeoutSec 20 -Description "Resumed both peers" -Condition {
        $gh = Try-Control 27901 "game_state"
        $gc = Try-Control 27902 "game_state"
        return ($gh -and $gc -and -not $gh.paused -and -not $gc.paused)
    } | Out-Null

    if ($sc1Spot -and $sc1Spot.found) {
        Try-Control 27901 "place_building" @{ buildingType = "ZX.Entities.SoldiersCenter"; builderId = [uint64]$cc1.id; x = $sc1Spot.x; y = $sc1Spot.y; sizeW = [int]$sc1Spot.sizeW; sizeH = [int]$sc1Spot.sizeH; instant = $true } | Out-Null
    }
    if ($sc2Spot -and $sc2Spot.found) {
        Try-Control 27902 "place_building" @{ buildingType = "ZX.Entities.SoldiersCenter"; builderId = [uint64]$cc2.id; x = $sc2Spot.x; y = $sc2Spot.y; sizeW = [int]$sc2Spot.sizeW; sizeH = [int]$sc2Spot.sizeH; instant = $true } | Out-Null
    }
    Start-Sleep -Seconds 2
    $wwSpot = Try-Control 27901 "find_build_spot" @{ buildingType = "ZX.Entities.WoodWorkshop"; cx = [int]$cc1.x; cy = [int]$cc1.y; sizeW = 3; sizeH = 3; maxRadius = 28 }
    if ($wwSpot -and $wwSpot.found) {
        Try-Control 27901 "place_building" @{ buildingType = "ZX.Entities.WoodWorkshop"; builderId = [uint64]$cc1.id; x = $wwSpot.x; y = $wwSpot.y; sizeW = [int]$wwSpot.sizeW; sizeH = [int]$wwSpot.sizeH; instant = $true } | Out-Null
    }
    Start-Sleep -Seconds 2
    $mkSpot = Try-Control 27902 "find_build_spot" @{ buildingType = "ZX.Entities.Market"; cx = [int]$cc2.x; cy = [int]$cc2.y; sizeW = 3; sizeH = 3; maxRadius = 28 }
    if ($mkSpot -and $mkSpot.found) {
        Try-Control 27902 "place_building" @{ buildingType = "ZX.Entities.Market"; builderId = [uint64]$cc2.id; x = $mkSpot.x; y = $mkSpot.y; sizeW = [int]$mkSpot.sizeW; sizeH = [int]$mkSpot.sizeH; instant = $true } | Out-Null
    }

    Start-Sleep -Seconds 3
    $mayorList = (Try-Control 27901 "list_mayors" @{ level = 0 }).mayors
    $mayorIdx = 0

    for ($r = 1; $r -le $Rounds; $r++) {
        if ($hProc.HasExited -or $cProc.HasExited) {
            Write-Warning "[Tier2] Process exited early at round $r!"
            break
        }
        $gh = Try-Control 27901 "game_state"
        $gc = Try-Control 27902 "game_state"
        if ($gh -and $gh.paused) {
            $pickId = if ($mayorIdx -eq 0) { "CoopMayor_ZeroTransferFee" } elseif ($mayorList -and $mayorList.Count -gt $mayorIdx) { [string]$mayorList[$mayorIdx].id } else { "CoopMayor_ZeroTransferFee" }
            $mayorIdx++
            Write-Host "[Tier2] Mayor modal open at tick $($gh.tick) -> selecting mayor '$pickId'..."
            Try-Control 27901 "mayor_select" @{ mayorId = $pickId } | Out-Null
            Start-Sleep -Milliseconds 1200
            $gh = Try-Control 27901 "game_state"
            $gc = Try-Control 27902 "game_state"
        }
        Write-Host "[Tier2] === Round $r/$Rounds (HostTick=$($gh.tick), ClientTick=$($gc.tick)) ==="

        # 1. Pre-compute build spots on both sides, then fire concurrent PlaceBuilding!
        $bType = if (($r % 2) -eq 0) { "ZX.Entities.TentHouse" } else { "ZX.Entities.WallWood" }
        $sz = if ($bType -match "TentHouse") { 2 } else { 1 }
        $sp1 = Try-Control 27901 "find_build_spot" @{ buildingType = $bType; cx = [int]$cc1.x; cy = [int]$cc1.y; sizeW = $sz; sizeH = $sz; maxRadius = 26 }
        $sp2 = Try-Control 27902 "find_build_spot" @{ buildingType = $bType; cx = [int]$cc2.x; cy = [int]$cc2.y; sizeW = $sz; sizeH = $sz; maxRadius = 26 }
        if ($sp1 -and $sp1.found) {
            Try-Control 27901 "place_building" @{ buildingType = $bType; builderId = [uint64]$cc1.id; x = $sp1.x; y = $sp1.y; sizeW = [int]$sp1.sizeW; sizeH = [int]$sp1.sizeH } | Out-Null
        }
        if ($sp2 -and $sp2.found) {
            Try-Control 27902 "place_building" @{ buildingType = $bType; builderId = [uint64]$cc2.id; x = $sp2.x; y = $sp2.y; sizeW = [int]$sp2.sizeW; sizeH = [int]$sp2.sizeH } | Out-Null
        }

        # 2. Concurrent combat micro on P1 and P2 squads + camera jumps
        $u1 = (Try-Control 27901 "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 20 }).entities | Where-Object { $_.owner -eq 1 }
        $u2 = (Try-Control 27902 "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 20 }).entities | Where-Object { $_.owner -eq 2 }
        $shift = if (($r % 2) -eq 0) { 14.0 } else { -10.0 }
        if ($u1 -and $u1.Count -gt 0) {
            $ids1 = @($u1 | ForEach-Object { [uint64]$_.id })
            Try-Control 27901 "move_units" @{ ids = $ids1; x = ([double]$cc1.x + $shift); y = ([double]$cc1.y + $shift); attack = $true } | Out-Null
            Try-Control 27901 "set_camera" @{ x = ([double]$cc1.x + $shift); y = ([double]$cc1.y + $shift); width = 48.0 } | Out-Null
        }
        if ($u2 -and $u2.Count -gt 0) {
            $ids2 = @($u2 | ForEach-Object { [uint64]$_.id })
            Try-Control 27902 "move_units" @{ ids = $ids2; x = ([double]$cc2.x - $shift); y = ([double]$cc2.y + $shift); attack = $true } | Out-Null
            Try-Control 27902 "set_camera" @{ x = ([double]$cc2.x - $shift); y = ([double]$cc2.y + $shift); width = 36.0 } | Out-Null
        }

        # 3. Concurrent barracks training + queue cancel
        $scs1 = (Try-Control 27901 "list_entities" @{ typeContains = "SoldiersCenter"; onlyPlayer = $true; limit = 10 }).entities | Where-Object { $_.owner -eq 1 }
        $scs2 = (Try-Control 27902 "list_entities" @{ typeContains = "SoldiersCenter"; onlyPlayer = $true; limit = 10 }).entities | Where-Object { $_.owner -eq 2 }
        if ($scs1 -and $scs1.Count -gt 0) {
            $bid1 = [uint64]$scs1[0].id
            Try-Control 27901 "train_unit" @{ barracksId = $bid1; unitType = "ZX.Entities.Ranger" } | Out-Null
            Try-Control 27901 "train_unit" @{ barracksId = $bid1; unitType = "ZX.Entities.Ranger" } | Out-Null
            if (($r % 2) -eq 0) { Try-Control 27901 "cancel_queued_order" @{ ids = @($bid1); slot = 0 } | Out-Null }
        }
        if ($scs2 -and $scs2.Count -gt 0) {
            $bid2 = [uint64]$scs2[0].id
            Try-Control 27902 "train_unit" @{ barracksId = $bid2; unitType = "ZX.Entities.Ranger" } | Out-Null
            Try-Control 27902 "train_unit" @{ barracksId = $bid2; unitType = "ZX.Entities.Ranger" } | Out-Null
            if (($r % 2) -eq 1) { Try-Control 27902 "cancel_queued_order" @{ ids = @($bid2); slot = 0 } | Out-Null }
        }

        # 4. Concurrent resource transfer & wonder crowdfund contribute/withdraw
        Try-Control 27901 "transfer_resource" @{ toPlayer = 2; resource = "Gold"; amount = 100 } | Out-Null
        Try-Control 27902 "transfer_resource" @{ toPlayer = 1; resource = "Wood"; amount = 10 } | Out-Null
        Try-Control 27901 "wonder_contribute" @{ wonder = "Telescope"; resource = "Gold"; amount = 500 } | Out-Null
        Try-Control 27902 "wonder_contribute" @{ wonder = "Telescope"; resource = "Gold"; amount = 500 } | Out-Null
        if (($r % 3) -eq 0) {
            Try-Control 27902 "wonder_withdraw" @{ wonder = "Telescope"; resource = "Gold"; amount = 500 } | Out-Null
        }

        # 5. Undo/Destroy one WoodWall if any exists to exercise concurrent structure removal + grid rebuild
        $walls1 = (Try-Control 27901 "list_entities" @{ typeContains = "WallWood"; onlyPlayer = $true; limit = 10 }).entities | Where-Object { $_.owner -eq 1 }
        $walls2 = (Try-Control 27902 "list_entities" @{ typeContains = "WallWood"; onlyPlayer = $true; limit = 10 }).entities | Where-Object { $_.owner -eq 2 }
        if (($r % 2) -eq 0 -and $walls1 -and $walls1.Count -gt 0) {
            Try-Control 27901 "issue_command" @{ ids = @([uint64]$walls1[0].id); commandName = "ZX.Commands.UndoBuilding"; buildingType = "ZX.Commands.UndoBuilding" } | Out-Null
        }
        if (($r % 2) -eq 0 -and $walls2 -and $walls2.Count -gt 0) {
            Try-Control 27902 "issue_command" @{ ids = @([uint64]$walls2[0].id); commandName = "ZX.Commands.UndoBuilding"; buildingType = "ZX.Commands.UndoBuilding" } | Out-Null
        }

        Start-Sleep -Seconds 6
    }

    $ghEnd = Try-Control 27901 "game_state"
    if ($ghEnd -and $ghEnd.paused) {
        Try-Control 27901 "mayor_select" @{ mayorId = "CoopMayor_ZeroTransferFee" } | Out-Null
        Start-Sleep -Seconds 1
    }
    Write-Host "[Tier2] Letting session settle for 14s to verify post-storm StateChecksum convergence..."
    Start-Sleep -Seconds 14
    $ghFinal = Try-Control 27901 "game_state"
    $gcFinal = Try-Control 27902 "game_state"
    Write-Host "[Tier2] Final ticks: Host=$($ghFinal.tick) | Client=$($gcFinal.tick)"

    $fsHost = Try-Control 27901 "faction_state"
    $fsClient = Try-Control 27902 "faction_state"
    Write-Host "[Tier2] Final economyHash: Host=$($fsHost.economyHash) | Client=$($fsClient.economyHash)"
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
}

Write-Host ""
Write-Host "==================== TIER 2 CONCURRENT STORM DIAGNOSTICS ===================="
foreach ($pair in @(@("HOST", $hostLog), @("CLIENT", $clientLog))) {
    $role = $pair[0]; $p = $pair[1]
    if (-not (Test-Path $p)) { Write-Host "[$role] MISSING LOG: $p"; continue }
    $errs = @(Select-String -Path $p -Pattern "\[ERROR\]" -SimpleMatch)
    $resyncs = @(Select-String -Path $p -Pattern "Auto-resync triggered|HARD DESYNC DETECTED")
    $idDrifts = @(Select-String -Path $p -Pattern "ID COUNTER DRIFT")
    $idCols = @(Select-String -Path $p -Pattern "ID-collision guard tripped")
    $matches = @(Select-String -Path $p -Pattern "\[StateChecksum\].*MATCH")
    $econAligns = @(Select-String -Path $p -Pattern "\[AsyncEconAlign\]|\[AsyncProdAlign\]|\[AsyncStructAlign\]")
    $midpoints = @(Select-String -Path $p -Pattern "\[ZombieMidpoint\]")

    Write-Host ("[{0}] Errors={1}, AutoResync/HardDesync={2}, IdCounterDrift={3}, IdCollisionGuard={4}, ChecksumMATCH={5}, AsyncEcon/Prod/Struct={6}" -f `
        $role, $errs.Count, $resyncs.Count, $idDrifts.Count, $idCols.Count, $matches.Count, $econAligns.Count)
    foreach ($r in ($resyncs | Select-Object -First 8)) { Write-Host "   RESYNC/HARD: $($r.Line)" }
    foreach ($d in ($idDrifts | Select-Object -First 6)) { Write-Host "   ID_DRIFT   : $($d.Line)" }
    foreach ($ea in ($econAligns | Select-Object -First 6)) { Write-Host "   ASYNC_ALIGN: $($ea.Line)" }
    foreach ($m in ($midpoints | Select-Object -Last 3)) { Write-Host "   MIDPOINT   : $($m.Line)" }
    foreach ($e in ($errs | Select-Object -First 6)) { Write-Host "   ERROR      : $($e.Line)" }
}
