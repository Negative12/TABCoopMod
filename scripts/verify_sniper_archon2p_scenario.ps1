# verify_sniper_archon2p_scenario.ps1
# End-to-end 2P Archon Loopback validation on fixed-seed map (seed=20261208):
#   Phase 1: Load 240-Sniper preset save -> issue ZX.Commands.Chase from both Host & Client to clear outward
#   Phase 2: Spawn economy/salary complex (EnergyWoodTower, PowerPlant, AdvancedFarm, Sawmill, Bank, Market, StoneHouse)
#            in the cleared Eastern/Southeastern plain -> verify goldProd flips positive
#   Phase 3: Pull Snipers back -> deploy rear defense line (WatchTowerStone + ShockingTower + Ballista + WallStone) +
#            garrison towers -> place bait TentHouse clusters along N/E/S/SW wave corridors -> concurrent build/demolish loop
#   Phase 4: Trigger Final Swarm -> observe bait infection & defense hold under continued concurrent commands -> audit logs

param(
    [string]$SaveName = "coop_sniper_archon2p",
    [string]$Chaos = "",
    [int]$ClearTicks = 1100,
    [int]$BuildDemolishRounds = 5,
    [int]$SwarmTicks = 1350,
    [int]$SwarmSeconds = 35,
    [int]$BootTimeoutSec = 60,
    [int]$LoadTimeoutSec = 120,
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
$RepoRoot = Resolve-TabRepoRoot
$exePath = Join-Path $GameDir "TheyAreBillions.exe"
if (-not (Test-Path $exePath)) { throw "Game exe not found: $exePath" }

$SavesDir = Join-Path $env:USERPROFILE "Documents\My Games\They Are Billions\Saves"
$BackupDir = "D:\TAB_Saves_Backup"

function Restore-PresetSave {
    foreach ($ext in @(".zxsav", ".zxcheck")) {
        $bak = Join-Path $BackupDir ($SaveName + $ext)
        $dst = Join-Path $SavesDir ($SaveName + $ext)
        if (-not (Test-Path $bak)) { throw "Backup save missing: $bak (Rule #9 violation prevented)" }
        Copy-Item $bak -Destination $dst -Force
    }
}

function Invoke-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{}, [int]$TimeoutMs = 30000)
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
    try { return Invoke-Control -Port $Port -Cmd $Cmd -Params $Params -TimeoutMs 10000 }
    catch { return $null }
}

function Wait-Until {
    param([scriptblock]$Condition, [int]$TimeoutSec = 45, [int]$IntervalMs = 300, [string]$Description = "condition")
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

function Resolve-AnyMayorIfPaused {
    param([ref]$MayorIndex)
    $st = Try-Control 27901 "game_state"
    if ($st -and $st.paused -and (-not $st.pausedBySession) -and (-not $st.levelEnded)) {
        $tier = [Math]::Max(1, [Math]::Min(4, [int]$script:mayorTier))
        $mayors = @((Try-Control 27901 "list_mayors" @{ level = $tier }).mayors | Where-Object { $_.active -and $_.id -ne "CoopMayor_ZeroTransferFee" })
        if (-not $mayors -or $mayors.Count -eq 0) {
            $mayors = @((Try-Control 27901 "list_mayors" @{ level = 0 }).mayors | Where-Object { $_.active -and $_.id -ne "CoopMayor_ZeroTransferFee" })
        }
        if ($mayors -and $mayors.Count -gt 0) {
            $idx = $MayorIndex.Value % $mayors.Count
            $MayorIndex.Value = $MayorIndex.Value + 1
            $pick = [string]$mayors[$idx].id
            Write-Host "      [Mayor] Auto-selecting tier-$tier mayor '$pick' at tick $($st.tick)..."
            Try-Control 27901 "mayor_select" @{ mayorId = $pick } | Out-Null
            Start-Sleep -Milliseconds 700
            $script:mayorTier = [Math]::Min(4, $tier + 1)
        }
    }
}

function Place-Cluster {
    param(
        [int]$Port,
        [string]$BuildingType,
        [ulong]$BuilderId,
        [array]$Anchors,
        [int]$MaxRadius = 8,
        [int]$MaxCount = 999,
        [int]$MinWood = 0,
        [int]$MinFood = 0,
        [int]$IdealFood = 0,
        [bool]$TowardWood = $false,
        [bool]$Force = $true,
        [int]$WaitAfterEachMs = 180
    )
    $placed = 0
    foreach ($a in $Anchors) {
        if ($placed -ge $MaxCount) { break }
        $findArgs = @{
            buildingType = $BuildingType
            cx = [int]$a[0]
            cy = [int]$a[1]
            sizeW = 2
            sizeH = 2
            maxRadius = $MaxRadius
        }
        if ($MinWood -gt 0) { $findArgs["minWood"] = $MinWood }
        if ($MinFood -gt 0) { $findArgs["minFood"] = $MinFood }
        if ($IdealFood -gt 0) { $findArgs["idealFood"] = $IdealFood }
        if ($TowardWood) { $findArgs["towardWood"] = $true }
        $spot = Try-Control $Port "find_build_spot" $findArgs
        if ($spot -and $spot.found) {
            $tickBefore = 0
            $gsBefore = Try-Control $Port "game_state" @{}
            if ($gsBefore -and $null -ne $gsBefore.tick) { $tickBefore = [int]$gsBefore.tick }
            $tool = if ($Force) { "force_place_building" } else { "place_building" }
            $res = Try-Control $Port $tool @{
                buildingType = $BuildingType
                builderId = $BuilderId
                x = $spot.x
                y = $spot.y
                sizeW = [int]$spot.sizeW
                sizeH = [int]$spot.sizeH
            }
            if ($res -and $res.dispatched) {
                $placed++
                # Wait until lockstep turn (InputDelayTicks) actually commits so the next find_build_spot
                # sees this building's footprint and Tesla supply expansion!
                $swWait = [System.Diagnostics.Stopwatch]::StartNew()
                while ($swWait.ElapsedMilliseconds -lt 1200) {
                    Start-Sleep -Milliseconds 90
                    $gsNow = Try-Control $Port "game_state" @{}
                    if ($gsNow -and [int]$gsNow.tick -ge ($tickBefore + 5)) { break }
                    if ($gsNow -and $gsNow.paused -and (-not $gsNow.pausedBySession) -and $Port -eq 27901) {
                        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$script:mayorIdx)
                    }
                }
                if ($WaitAfterEachMs -gt 90) {
                    $extra = $WaitAfterEachMs - [int]$swWait.ElapsedMilliseconds
                    if ($extra -gt 0) { Start-Sleep -Milliseconds $extra }
                }
            }
        }
    }
    return $placed
}

Restore-PresetSave
Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

$hostLog = Join-Path $GameDir "TABCoopMod.sniper_archon_host.log"
$clientLog = Join-Path $GameDir "TABCoopMod.sniper_archon_client.log"
Remove-Item $hostLog, $clientLog -Force -ErrorAction SilentlyContinue

$shotDir = Join-Path $RepoRoot "reports\sniper_archon2p_shots"
New-Item -ItemType Directory -Force -Path $shotDir | Out-Null
Get-ChildItem $shotDir -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

function Start-Peer {
    param([string]$Role, [int]$Port)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.WorkingDirectory = $GameDir
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables.Remove("TABCOOP_TEST")
    $psi.EnvironmentVariables["TABCOOP_CONTROL_PORT"] = "$Port"
    $psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = "0"
    $psi.EnvironmentVariables["TABCOOP_SHOT_DIR"] = $shotDir
    $psi.EnvironmentVariables["TABCOOP_ROLE"] = $Role
    $psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = "TABCoopMod.$Role.log"
    $psi.EnvironmentVariables["TABCOOP_PERF_DIAG"] = "1"
    if (-not [string]::IsNullOrWhiteSpace($Chaos)) {
        $psi.EnvironmentVariables["TABCOOP_CHAOS"] = $Chaos
    } else {
        $psi.EnvironmentVariables.Remove("TABCOOP_CHAOS")
    }
    return [System.Diagnostics.Process]::Start($psi)
}

$mayorIdx = 0
$mayorTier = 1
$hProc = $null
$cProc = $null

try {
    Write-Host "[1/6] Launching Host (27901) & Client (27902) for 2P Archon verification..."
    $hProc = Start-Peer -Role "sniper_archon_host" -Port 27901
    Start-Sleep -Milliseconds 1200
    $cProc = Start-Peer -Role "sniper_archon_client" -Port 27902

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Both mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    if ((Invoke-Control 27901 "lobby_state").coopGameMode -ne "Archon") {
        Invoke-Control 27901 "lobby_action" @{ action = "toggle_game_mode" } | Out-Null
    }

    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null
    Wait-Until -TimeoutSec 20 -Description "2 peers in Archon lobby" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.peers.Count -eq 2 -and $h.coopGameMode -eq "Archon")
    } | Out-Null

    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart" -Condition { (Invoke-Control 27901 "lobby_state").canStart } | Out-Null

    Write-Host "[2/6] Loading preset save '$SaveName'..."
    Invoke-Control 27901 "lobby_action" @{ action = "load_save"; save = $SaveName } | Out-Null
    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both in synced level" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.inLevel -and -not $h.loading -and $c.inLevel -and -not $c.loading)
    } | Out-Null
    Start-Sleep -Milliseconds 1200

    Invoke-Control 27901 "set_resume_countdown" @{ enabled = $false } | Out-Null
    Start-Sleep -Milliseconds 300
    $stInit = Invoke-Control 27901 "game_state"
    if ($stInit.pausedBySession -or $stInit.paused) {
        Invoke-Control 27901 "request_pause" @{ paused = $false } | Out-Null
    }
    Wait-Until -TimeoutSec 15 -Description "Game unpaused and running" -Condition {
        $gh = Try-Control 27901 "game_state"
        $gc = Try-Control 27902 "game_state"
        return ($gh -and $gc -and (-not $gh.pausedBySession) -and (-not $gc.pausedBySession))
    } | Out-Null

    # Set deterministic 4x speed for brisk clearing & wave testing
    Invoke-Control 27901 "set_game_speed" @{ speed = 4 } | Out-Null
    Start-Sleep -Milliseconds 500

    $ccs = (Invoke-Control 27901 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true }).entities
    Assert-True ($ccs.Count -ge 1) "CommandCenter missing"
    $ccId = [uint64]$ccs[0].id

    $snipers0 = (Invoke-Control 27901 "list_entities" @{ typeContains = "Sniper"; onlyPlayer = $true; limit = 500 }).entities
    $metrics0 = Invoke-Control 27901 "map_metrics" @{}
    $eco0 = Invoke-Control 27901 "economy_state" @{}
    Write-Host ("[2/6] Initial state: Snipers={0}, Zombies={1}, Gold={2}, GoldProd={3}, ArmyGold={4}" -f `
        $snipers0.Count, $metrics0.zombiesTotal, $eco0.gold, $eco0.goldProd, $eco0.armyGold)
    Assert-True ($snipers0.Count -ge 200) "Expected >=200 initial Snipers, got $($snipers0.Count)"
    Assert-True ($eco0.goldProd -lt 0) "Expected initial negative goldProd due to sniper salary, got $($eco0.goldProd)"

    # Phase 1: Issue ZX.Commands.Chase simultaneously from Host & Client (120 each) for outward auto-clear!
    Write-Host "[3/6] Phase 1: Issuing ZX.Commands.Chase to $($snipers0.Count) Snipers ($ClearTicks ticks @ 4x speed)..."
    $half = [int][Math]::Floor($snipers0.Count / 2)
    $idsHost = @($snipers0[0..($half - 1)] | ForEach-Object { [uint64]$_.id })
    $idsClient = @($snipers0[$half..($snipers0.Count - 1)] | ForEach-Object { [uint64]$_.id })

    $qClear = [int][Math]::Max(1, [Math]::Floor($snipers0.Count / 4))
    $clearTargets = @(@(256, 222), @(290, 256), @(256, 290), @(222, 256))
    $clearStartTick = [int](Invoke-Control 27901 "game_state").tick
    for ($cq = 0; $cq -lt 4; $cq++) {
        $cStart = $cq * $qClear
        $cEnd = if ($cq -eq 3) { $snipers0.Count - 1 } else { [Math]::Min($snipers0.Count - 1, ($cq + 1) * $qClear - 1) }
        if ($cStart -le $cEnd) {
            $cIds = @($snipers0[$cStart..$cEnd] | ForEach-Object { [uint64]$_.id })
            $ct = $clearTargets[$cq]
            $portUse = if (($cq % 2) -eq 0) { 27901 } else { 27902 }
            Invoke-Control $portUse "issue_command" @{ type = 2; commandName = "ZX.Commands.Attack"; ids = $cIds; x = [double]$ct[0]; y = [double]$ct[1] } | Out-Null
        }
    }

    $attackTicks = [int][Math]::Floor($ClearTicks * 0.6)
    $swClear = [System.Diagnostics.Stopwatch]::StartNew()
    while ($swClear.Elapsed.TotalSeconds -lt 30) {
        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
        $gsClr = Try-Control 27901 "game_state" @{}
        if ($gsClr -and [int]$gsClr.tick -ge ($clearStartTick + $attackTicks)) { break }
        Start-Sleep -Milliseconds 600
    }
    Invoke-Control 27901 "issue_command" @{ type = 1; commandName = "ZX.Commands.Chase"; ids = $idsHost } | Out-Null
    Invoke-Control 27902 "issue_command" @{ type = 1; commandName = "ZX.Commands.Chase"; ids = $idsClient } | Out-Null
    while ($swClear.Elapsed.TotalSeconds -lt 50) {
        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
        $gsClr = Try-Control 27901 "game_state" @{}
        if ($gsClr -and [int]$gsClr.tick -ge ($clearStartTick + $ClearTicks)) { break }
        Start-Sleep -Milliseconds 700
    }

    $metricsAfterClear = Invoke-Control 27901 "map_metrics" @{}
    $ecoAfterClear = Invoke-Control 27901 "economy_state" @{}
    $killedCount = $metrics0.zombiesTotal - $metricsAfterClear.zombiesTotal
    Write-Host ("[3/6] Outward clear complete: Zombies {0} -> {1} (cleared {2}), DoomVillages={3}, Gold={4}, GoldProd={5}, Tick={6}" -f `
        $metrics0.zombiesTotal, $metricsAfterClear.zombiesTotal, $killedCount, $metricsAfterClear.doomVillages, $ecoAfterClear.gold, $ecoAfterClear.goldProd, (Invoke-Control 27901 "game_state").tick)
    Assert-True ($killedCount -ge 100) "Expected Snipers on Chase to clear >=100 zombies, cleared $killedCount"

    Invoke-Control 27901 "capture_panorama" @{ path = (Join-Path $shotDir "01_after_clear.jpg"); resolution = 2048; reveal = $true } | Out-Null

    # Phase 2: Spawn salary & support economy buildings in cleared Eastern / Southeastern plains
    Write-Host "[4/6] Phase 2: Spawning salary & support economy complex in cleared E/SE plain..."
    # Slow briefly to 1x while placing clean grid rings so ticks stay tidy
    Invoke-Control 27901 "set_game_speed" @{ speed = 2 } | Out-Null
    Start-Sleep -Milliseconds 300

    # Pull Snipers back to inner perimeter & deploy defense turrets BEFORE building the economy complex so stray roamers cannot infect unguarded houses!
    $liveSnipersP2 = @((Invoke-Control 27901 "list_entities" @{ typeContains = "Sniper"; onlyPlayer = $true; limit = 500 }).entities)
    $nLiveP2 = $liveSnipersP2.Count
    $qP2 = [int][Math]::Max(1, [Math]::Floor($nLiveP2 / 4))
    $rallyPoints = @(
        @(248, 244),  # NW/N inner defense
        @(276, 256),  # E inner defense
        @(264, 272),  # S/SE inner defense
        @(242, 258)   # W/SW inner defense
    )
    $moveStartTick = [int](Invoke-Control 27901 "game_state").tick
    for ($sq = 0; $sq -lt 4 -and $nLiveP2 -gt 0; $sq++) {
        $start = $sq * $qP2
        $end = if ($sq -eq 3) { $nLiveP2 - 1 } else { [Math]::Min($nLiveP2 - 1, ($sq + 1) * $qP2 - 1) }
        if ($start -le $end) {
            $sqIds = @($liveSnipersP2[$start..$end] | ForEach-Object { [uint64]$_.id })
            $rp = $rallyPoints[$sq]
            $portUse = if (($sq % 2) -eq 0) { 27901 } else { 27902 }
            Invoke-Control $portUse "issue_command" @{ type = 2; commandName = "ZX.Commands.Attack"; ids = $sqIds; x = [double]$rp[0]; y = [double]$rp[1] } | Out-Null
        }
    }

    # Ring 1: Expand Tesla grid in <=9-cell hops across S/E/NW/W cleared zones (incl. outer green clearings for Farms)
    $teslaRing1 = @(
        @(256, 266), @(266, 256), @(246, 248), @(246, 264),
        @(264, 274), @(274, 264), @(276, 254), @(274, 244),
        @(256, 282), @(272, 282), @(284, 268), @(286, 254),
        @(238, 238), @(230, 232), @(236, 272), @(286, 244),
        @(264, 290), @(280, 284), @(294, 262), @(226, 248)
    )
    $t1 = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.EnergyWoodTower" -BuilderId $ccId -Anchors $teslaRing1 -MaxRadius 10 -WaitAfterEachMs 200
    Start-Sleep -Milliseconds 300

    # Place PowerPlants + ShockingTower + Executor guards early around inner perimeter BEFORE civilian houses!
    $guardPP = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.PowerPlant" -BuilderId $ccId -Anchors @(
        @(276, 246), @(268, 272), @(246, 246), @(274, 260)
    ) -MaxRadius 14 -MaxCount 4 -WaitAfterEachMs 150
    $shockPlaced = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.ShockingTower" -BuilderId $ccId -Anchors @(
        @(234, 234), @(276, 236), @(288, 254), @(278, 278), @(256, 286), @(230, 260)
    ) -MaxRadius 10 -MaxCount 6 -WaitAfterEachMs 180
    $execPlaced = Place-Cluster -Port 27902 -BuildingType "ZX.Entities.Executor" -BuilderId $ccId -Anchors @(
        @(242, 236), @(280, 242), @(286, 262), @(260, 282), @(234, 254), @(242, 276)
    ) -MaxRadius 10 -MaxCount 4 -WaitAfterEachMs 180
    $wallPlaced = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.WallStone" -BuilderId $ccId -Anchors @(
        @(240, 236), @(242, 236), @(244, 236), @(246, 236), @(248, 236),
        @(288, 248), @(288, 250), @(288, 252), @(288, 254), @(288, 256), @(288, 258), @(288, 260),
        @(276, 272), @(278, 274), @(280, 274), @(282, 276),
        @(254, 282), @(256, 282), @(258, 282), @(260, 282), @(262, 282), @(264, 282),
        @(234, 252), @(234, 254), @(234, 256), @(234, 258), @(234, 260), @(234, 262)
    ) -MaxRadius 8 -MaxCount 26 -WaitAfterEachMs 120

    # Brief 60-tick settle (Snipers were already retreating during Tesla/Shocking/Executor placement)
    $swRetreat = [System.Diagnostics.Stopwatch]::StartNew()
    while ($swRetreat.Elapsed.TotalSeconds -lt 5) {
        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
        $gsRet = Try-Control 27901 "game_state" @{}
        if ($gsRet -and [int]$gsRet.tick -ge ($moveStartTick + 120)) { break }
        Start-Sleep -Milliseconds 350
    }

    # Wave 1 support: PowerPlants (up to 9 initial), AdvancedFarms placed on OUTER green meadows so inner housing district stays open!
    $ppPlaced = $guardPP + (Place-Cluster -Port 27901 -BuildingType "ZX.Entities.PowerPlant" -BuilderId $ccId -Anchors @(
        @(280, 264), @(278, 244), @(262, 242), @(272, 274), @(248, 270), @(242, 246), @(284, 250), @(236, 262)
    ) -MaxRadius 20 -MaxCount 5 -WaitAfterEachMs 150)
    $farmPlaced = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.AdvancedFarm" -BuilderId $ccId -Anchors @(
        @(264, 282), @(276, 282), @(252, 284), @(284, 272), @(286, 258), @(286, 244),
        @(236, 238), @(248, 232), @(230, 244), @(266, 234), @(276, 236), @(234, 268),
        @(288, 266), @(242, 286), @(228, 258), @(258, 230)
    ) -MaxRadius 24 -MaxCount 16 -MinFood 4 -IdealFood 45 -WaitAfterEachMs 130
    $sawPlaced = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.Sawmill" -BuilderId $ccId -Anchors @(@(256, 234), @(256, 278), @(264, 244), @(236, 250), @(282, 264)) -MaxRadius 18 -MaxCount 4 -MinWood 2 -IdealWood 8 -WaitAfterEachMs 140
    $whPlaced = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.WareHouse" -BuilderId $ccId -Anchors @(@(270, 256), @(260, 266), @(266, 260)) -MaxRadius 10 -MaxCount 2 -WaitAfterEachMs 140
    $bankPlaced = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.Bank" -BuilderId $ccId -Anchors @(@(266, 256), @(248, 256), @(260, 264)) -MaxRadius 10 -MaxCount 2 -WaitAfterEachMs 140
    $mktPlaced = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.Market" -BuilderId $ccId -Anchors @(@(262, 258), @(254, 262), @(268, 252)) -MaxRadius 10 -MaxCount 1 -WaitAfterEachMs 140

    # Pack 2x2 StoneHouses tightly inside cleared inner core & Bank/Market aura (spiral MaxRadius=12 if tight)
    $houseAnchors = @()
    for ($hx = 240; $hx -le 278; $hx += 2) {
        for ($hy = 238; $hy -le 276; $hy += 2) {
            $houseAnchors += ,@($hx, $hy)
        }
    }
    $shPlaced = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.StoneHouse" -BuilderId $ccId -Anchors ($houseAnchors[0..35]) -MaxRadius 10 -MaxCount 36 -WaitAfterEachMs 120

    # Place up to 62 StoneHouses while maintaining >=80 FoodFree & >=65 EnergyFree margin for forward Bait houses
    for ($hi = 36; $hi -lt $houseAnchors.Count -and $shPlaced -lt 62; $hi++) {
        $ha = $houseAnchors[$hi]
        $ecoChk = Try-Control 27901 "economy_state" @{}
        if ($ecoChk -and ($ecoChk.energyFree -lt 65 -or $ecoChk.foodFree -lt 80)) {
            if ($ecoChk.energyFree -lt 65) {
                $ppPlaced += Place-Cluster -Port 27901 -BuildingType "ZX.Entities.PowerPlant" -BuilderId $ccId -Anchors @(@(284,268), @(238,270), @(274,236), @(242,236)) -MaxRadius 16 -MaxCount 1 -WaitAfterEachMs 140
            }
            if ($ecoChk.foodFree -lt 80) {
                $farmPlaced += Place-Cluster -Port 27901 -BuildingType "ZX.Entities.AdvancedFarm" -BuilderId $ccId -Anchors @(@(276,284), @(232,246), @(288,260), @(256,286), @(270,276)) -MaxRadius 28 -MaxCount 2 -MinFood 4 -IdealFood 40 -WaitAfterEachMs 140
            }
            $ecoChk2 = Try-Control 27901 "economy_state" @{}
            if ($ecoChk2 -and ($ecoChk2.energyFree -lt 55 -or $ecoChk2.foodFree -lt 70)) { break }
        }
        $shPlaced += Place-Cluster -Port 27901 -BuildingType "ZX.Entities.StoneHouse" -BuilderId $ccId -Anchors @(,$ha) -MaxRadius 12 -MaxCount 1 -WaitAfterEachMs 120
    }

    # Wait up to 30s at 4x until Mayors and colony economy stats settle and GoldProd > 150 with Gold >= 400 (auto top-up Power/Farm/House if tight)
    Invoke-Control 27901 "set_game_speed" @{ speed = 4 } | Out-Null
    $swWaitCol = [System.Diagnostics.Stopwatch]::StartNew()
    $ppTopUps = 0
    $farmTopUps = 0
    $houseTopUps = 0
    while ($swWaitCol.Elapsed.TotalSeconds -lt 30) {
        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
        $ecoPoll = Try-Control 27901 "economy_state" @{}
        if ($ecoPoll) {
            if ($ecoPoll.energyFree -lt 60 -and $ppTopUps -lt 5) {
                $ppTopUps++
                $addedPP = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.PowerPlant" -BuilderId $ccId -Anchors @(@(284,268), @(238,270), @(274,236), @(242,236), @(268,284), @(288,248), @(252,234)) -MaxRadius 24 -MaxCount 1 -WaitAfterEachMs 140
                $ppPlaced += $addedPP
                if ($addedPP -gt 0) { continue }
            }
            if ($ecoPoll.foodFree -lt 55 -and $farmTopUps -lt 5) {
                $farmTopUps++
                $addedFarms = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.AdvancedFarm" -BuilderId $ccId -Anchors @(@(258,288), @(290,256), @(226,256), @(260,228), @(246,276), @(274,274), @(276,242), @(242,244)) -MaxRadius 32 -MaxCount 2 -MinFood 2 -IdealFood 35 -WaitAfterEachMs 130
                $farmPlaced += $addedFarms
                if ($addedFarms -gt 0) { continue }
            }
            if ($ecoPoll.goldProd -le 180 -and $ecoPoll.foodFree -ge 75 -and $ecoPoll.energyFree -ge 70 -and $houseTopUps -lt 6) {
                $houseTopUps++
                $shPlaced += Place-Cluster -Port 27901 -BuildingType "ZX.Entities.StoneHouse" -BuilderId $ccId -Anchors @(@(262,250), @(250,262), @(274,250), @(246,248), @(268,266), @(256,242), @(264,270)) -MaxRadius 22 -MaxCount 3 -WaitAfterEachMs 120
                continue
            }
            if ($ecoPoll.goldProd -gt 150 -and $ecoPoll.gold -ge 400 -and $ecoPoll.foodFree -ge 50 -and $ecoPoll.energyFree -ge 60) { break }
        }
        Start-Sleep -Milliseconds 600
    }

    $ecoAfterSalaryHost = Invoke-Control 27901 "economy_state" @{}
    $ecoAfterSalaryClient = Invoke-Control 27902 "economy_state" @{}
    Write-Host ("[4/6] Salary complex spawned (Tesla={0}, PP={1}, Farm={2}, Saw={3}, WH={4}, Bank={5}, Mkt={6}, StoneHouse={7})" -f `
        $t1, $ppPlaced, $farmPlaced, $sawPlaced, $whPlaced, $bankPlaced, $mktPlaced, $shPlaced)
    Write-Host ("      Host Eco  : GoldProd={0}, ArmyGold={1}, StructGold={2}, WorkersFree={3}, FoodFree={4}, EnergyFree={5}, Colonists={6}" -f `
        $ecoAfterSalaryHost.goldProd, $ecoAfterSalaryHost.armyGold, $ecoAfterSalaryHost.structGold, $ecoAfterSalaryHost.workersFree, $ecoAfterSalaryHost.foodFree, $ecoAfterSalaryHost.energyFree, $ecoAfterSalaryHost.colonists)
    Write-Host ("      Client Eco: GoldProd={0}, WorkersFree={1}, FoodFree={2}, EnergyFree={3}" -f `
        $ecoAfterSalaryClient.goldProd, $ecoAfterSalaryClient.workersFree, $ecoAfterSalaryClient.foodFree, $ecoAfterSalaryClient.energyFree)

    Assert-True ($ecoAfterSalaryHost.goldProd -gt 0) "Expected goldProd > 0 after spawning salary buildings, got $($ecoAfterSalaryHost.goldProd)"
    Assert-True ($ecoAfterSalaryHost.energyFree -gt 0) "Expected energyFree > 0, got $($ecoAfterSalaryHost.energyFree)"
    Assert-True ($ecoAfterSalaryHost.foodFree -gt 0) "Expected foodFree > 0, got $($ecoAfterSalaryHost.foodFree)"

    # Phase 3: Finish WatchTowerStone + WallStone rear defense -> wait for Snipers -> garrison WatchTowers -> place bait TentHouses -> concurrent build/demolish
    Write-Host "[5/6] Phase 3: Finishing rear defense, garrisoning WatchTowers, placing forward infection bait, running $BuildDemolishRounds concurrent build/demolish rounds..."
    Invoke-Control 27901 "set_game_speed" @{ speed = 4 } | Out-Null
    Start-Sleep -Milliseconds 200

    # Rear WatchTowers (WallStones already deployed early to shield outer Farms)
    $watchPlaced = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.WatchTowerStone" -BuilderId $ccId -Anchors @(@(248, 244), @(276, 256), @(264, 272), @(242, 258)) -MaxRadius 10 -WaitAfterEachMs 240

    # Re-issue short Move pull for any Sniper still slightly outside WatchTower garrison radius (in case Attack/Move finished far out)
    $swPull = [System.Diagnostics.Stopwatch]::StartNew()
    while ($swPull.Elapsed.TotalSeconds -lt 12) {
        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
        $gsPull = Try-Control 27901 "game_state" @{}
        if ($gsPull -and [int]$gsPull.tick -ge ($moveStartTick + 360)) { break }
        Start-Sleep -Milliseconds 500
    }

    $watchTowers = @((Try-Control 27901 "list_entities" @{ typeContains = "WatchTowerStone"; onlyPlayer = $true; limit = 50 }).entities)
    $watchTowerIds = @($watchTowers | ForEach-Object { [uint64]$_.id })
    $curSnipersForGarrison = @((Invoke-Control 27901 "list_entities" @{ typeContains = "Sniper"; onlyPlayer = $true; limit = 500 }).entities)
    $allSniperIdsForGarrison = @($curSnipersForGarrison | ForEach-Object { [uint64]$_.id })
    $garrisonRes = Try-Control 27901 "tower_garrison" @{ onePerEmpty = $false; radius = 65; unitIds = $allSniperIdsForGarrison; towerIds = $watchTowerIds }
    $assignedGarrison = if ($garrisonRes -and $null -ne $garrisonRes.totalAssigned) { [int]$garrisonRes.totalAssigned } else { 0 }

    # Wait up to 240 simulation ticks (~8s) for assigned Snipers to step inside WatchTowers before putting others on Attack!
    $garrisonStartTick = [int](Invoke-Control 27901 "game_state").tick
    $garrisonedIds = New-Object 'System.Collections.Generic.HashSet[uint64]'
    $swGar = [System.Diagnostics.Stopwatch]::StartNew()
    while ($assignedGarrison -gt 0 -and $swGar.Elapsed.TotalSeconds -lt 12) {
        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
        $garrisonedIds.Clear()
        foreach ($tid in $watchTowerIds) {
            $slotInfo = Try-Control 27901 "get_tower_slots" @{ towerId = $tid }
            if ($slotInfo -and $slotInfo.slots) {
                foreach ($s in $slotInfo.slots) {
                    if ($s.occupied -and $s.unitId -gt 0) { [void]$garrisonedIds.Add([uint64]$s.unitId) }
                }
            }
        }
        if ($garrisonedIds.Count -ge $assignedGarrison) { break }
        $gsGar = Try-Control 27901 "game_state" @{}
        if ($gsGar -and [int]$gsGar.tick -ge ($garrisonStartTick + 240)) { break }
        Start-Sleep -Milliseconds 500
    }

    Write-Host "      Defense deployed: WatchTower=$watchPlaced, Shocking=$shockPlaced, Executor=$execPlaced, WallStone=$wallPlaced | GarrisonAssigned=$assignedGarrison, InTowers=$($garrisonedIds.Count)"
    Assert-True ($assignedGarrison -gt 0) "Expected tower_garrison to assign >= 1 Sniper, got $assignedGarrison"

    $outsideSnipers = @($curSnipersForGarrison | Where-Object { -not $garrisonedIds.Contains([uint64]$_.id) })
    $nOutside = $outsideSnipers.Count
    $qOut = [int][Math]::Max(1, [Math]::Floor($nOutside / 4))
    for ($sq = 0; $sq -lt 4 -and $nOutside -gt 0; $sq++) {
        $start = $sq * $qOut
        $end = if ($sq -eq 3) { $nOutside - 1 } else { [Math]::Min($nOutside - 1, ($sq + 1) * $qOut - 1) }
        if ($start -le $end) {
            $sqIds = @($outsideSnipers[$start..$end] | ForEach-Object { [uint64]$_.id })
            $rp = $rallyPoints[$sq]
            $portUse = if (($sq % 2) -eq 0) { 27901 } else { 27902 }
            Try-Control $portUse "issue_command" @{ type = 2; commandName = "ZX.Commands.Attack"; ids = $sqIds; x = [double]$rp[0]; y = [double]$rp[1] } | Out-Null
        }
    }

    # Extend Tesla network forward into N/E/S/SW wave corridors in <=9-cell hops so bait TentHouses are powered!
    $baitTeslas = @(
        @(246, 246), @(238, 238), @(230, 230),
        @(296, 256), @(304, 256),
        @(256, 286), @(256, 294), @(256, 302),
        @(246, 264), @(238, 272), @(230, 280)
    )
    $t2 = Place-Cluster -Port 27901 -BuildingType "ZX.Entities.EnergyWoodTower" -BuilderId $ccId -Anchors $baitTeslas -MaxRadius 10 -WaitAfterEachMs 260
    Start-Sleep -Milliseconds 600

    $baitAnchors = @(
        @(226, 224), @(230, 226), @(224, 230), @(232, 222), @(234, 234),   # NW corridor (N wave)
        @(300, 252), @(304, 256), @(300, 260), @(296, 256), @(292, 252),   # E corridor (E wave)
        @(252, 296), @(256, 300), @(260, 296), @(256, 292), @(252, 288),   # S corridor (S wave)
        @(226, 280), @(230, 284), @(224, 284), @(234, 278), @(234, 272)    # SW corridor (W/SW wave)
    )
    $baitPlaced = Place-Cluster -Port 27902 -BuildingType "ZX.Entities.TentHouse" -BuilderId $ccId -Anchors $baitAnchors -MaxRadius 10 -MaxCount 10 -WaitAfterEachMs 200
    Start-Sleep -Milliseconds 800
    Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
    Write-Host "      Forward bait cluster placed: BaitTeslas=$t2, BaitTentHouses=$baitPlaced"
    Assert-True ($baitPlaced -ge 4) "Expected >=4 forward bait TentHouses placed, got $baitPlaced"

    Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
    Invoke-Control 27901 "capture_panorama" @{ path = (Join-Path $shotDir "02_defense_and_bait.jpg"); resolution = 2048; reveal = $true } | Out-Null

    # Repeated concurrent Build & Demolish loop (real Build + UndoBuilding/Destroy from both Host & Client!)
    $builtCycle = 0
    $demolishedCycle = 0
    for ($r = 1; $r -le $BuildDemolishRounds; $r++) {
        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
        $spH = Try-Control 27901 "find_build_spot" @{ buildingType = "ZX.Entities.WallWood"; cx = 256; cy = 256; sizeW = 1; sizeH = 1; maxRadius = 22 }
        $spC = Try-Control 27902 "find_build_spot" @{ buildingType = "ZX.Entities.TentHouse"; cx = 256; cy = 256; sizeW = 2; sizeH = 2; maxRadius = 22 }
        if ($spH -and $spH.found) {
            $pbH = Try-Control 27901 "place_building" @{ buildingType = "ZX.Entities.WallWood"; builderId = $ccId; x = $spH.x; y = $spH.y; sizeW = 1; sizeH = 1 }
            if ($pbH -and $pbH.dispatched) { $builtCycle++ }
        }
        if ($spC -and $spC.found) {
            $pbC = Try-Control 27902 "place_building" @{ buildingType = "ZX.Entities.TentHouse"; builderId = $ccId; x = $spC.x; y = $spC.y; sizeW = 2; sizeH = 2 }
            if ($pbC -and $pbC.dispatched) { $builtCycle++ }
        }
        Start-Sleep -Milliseconds 1400
        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)

        # Demolish / Undo the newly placed WallWood & TentHouse near CC (never touch outer bait tents)
        $walls = (Try-Control 27901 "list_entities" @{ typeContains = "WallWood"; onlyPlayer = $true; nearX = 256; nearY = 256; limit = 4 }).entities
        if ($walls -and $walls.Count -gt 0) {
            $wId = [uint64]$walls[0].id
            $cmdName = if (($r % 2) -eq 0) { "ZX.Commands.Destroy" } else { "ZX.Commands.UndoBuilding" }
            $dm = Try-Control 27902 "issue_command" @{ type = 1; commandName = $cmdName; ids = @($wId) }
            if ($dm -and $dm.dispatched) { $demolishedCycle++ }
        }
        $nearTents = @((Try-Control 27902 "list_entities" @{ typeContains = "TentHouse"; onlyPlayer = $true; nearX = 256; nearY = 256; limit = 8 }).entities | Where-Object {
            ([Math]::Abs($_.x - 256) + [Math]::Abs($_.y - 256)) -lt 28
        })
        if ($nearTents -and $nearTents.Count -gt 0) {
            $tId = [uint64]$nearTents[0].id
            $dm2 = Try-Control 27901 "issue_command" @{ type = 1; commandName = "ZX.Commands.UndoBuilding"; ids = @($tId) }
            if ($dm2 -and $dm2.dispatched) { $demolishedCycle++ }
        }
        Start-Sleep -Milliseconds 900
    }
    Write-Host "      Concurrent Build/Demolish cycles completed: built=$builtCycle, demolished=$demolishedCycle"
    Assert-True ($builtCycle -ge 4 -and $demolishedCycle -ge 2) "Build/Demolish stress too low (built=$builtCycle, demolished=$demolishedCycle)"

    # Phase 4: Trigger Final Swarm -> observe bait infection & defense combat + continued concurrent commands!
    Write-Host "[6/6] Phase 4: Triggering Final Swarm & running >=1200 simulation ticks @ 4x combat/infection + concurrent build/demolish..."
    $tentsBeforeSwarm = @((Invoke-Control 27901 "list_entities" @{ typeContains = "TentHouse"; onlyPlayer = $true; limit = 500 }).entities | Where-Object {
        ([Math]::Abs($_.x - 256) + [Math]::Abs($_.y - 256)) -ge 28
    }).Count
    Invoke-Control 27901 "set_game_speed" @{ speed = 4 } | Out-Null
    $swarmStartTick = [int](Invoke-Control 27901 "game_state").tick
    Invoke-Control 27901 "trigger_final_swarm" @{} | Out-Null

    $swSwarm = [System.Diagnostics.Stopwatch]::StartNew()
    $swarmRound = 0
    $shotTakenMid = $false
    while ($swSwarm.Elapsed.TotalSeconds -lt 70) {
        if ($hProc.HasExited -or $cProc.HasExited) { throw "Game process exited unexpectedly during Final Swarm!" }
        Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
        $swarmRound++
        $gsCur = Try-Control 27901 "game_state" @{}
        $elapsedTicks = if ($gsCur) { [int]$gsCur.tick - $swarmStartTick } else { 0 }

        # Continue concurrent build/demolish during live swarm!
        if (($swarmRound % 2) -eq 1) {
            $sp = Try-Control 27901 "find_build_spot" @{ buildingType = "ZX.Entities.WallWood"; cx = 256; cy = 256; sizeW = 1; sizeH = 1; maxRadius = 22 }
            if ($sp -and $sp.found) {
                Try-Control 27901 "place_building" @{ buildingType = "ZX.Entities.WallWood"; builderId = $ccId; x = $sp.x; y = $sp.y; sizeW = 1; sizeH = 1 } | Out-Null
            }
        } else {
            $wl = (Try-Control 27902 "list_entities" @{ typeContains = "WallWood"; onlyPlayer = $true; nearX = 256; nearY = 256; limit = 4 }).entities
            if ($wl -and $wl.Count -gt 0) {
                Try-Control 27902 "issue_command" @{ type = 1; commandName = "ZX.Commands.UndoBuilding"; ids = @([uint64]$wl[0].id) } | Out-Null
            }
        }

        if ($elapsedTicks -ge 650 -and -not $shotTakenMid) {
            $shotTakenMid = $true
            Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
            Try-Control 27901 "capture_panorama" @{ path = (Join-Path $shotDir "03_mid_swarm_infection.jpg"); resolution = 2048; reveal = $true } | Out-Null
        }
        if ($elapsedTicks -ge $SwarmTicks -and $swSwarm.Elapsed.TotalSeconds -ge $SwarmSeconds) { break }
        Start-Sleep -Milliseconds 2500
    }

    Resolve-AnyMayorIfPaused -MayorIndex ([ref]$mayorIdx)
    Invoke-Control 27901 "capture_panorama" @{ path = (Join-Path $shotDir "04_post_swarm.jpg"); resolution = 2048; reveal = $true } | Out-Null

    $ghEnd = Invoke-Control 27901 "game_state"
    $gcEnd = Invoke-Control 27902 "game_state"
    $tentsAfterSwarm = @((Invoke-Control 27901 "list_entities" @{ typeContains = "TentHouse"; onlyPlayer = $true; limit = 500 }).entities | Where-Object {
        ([Math]::Abs($_.x - 256) + [Math]::Abs($_.y - 256)) -ge 28
    }).Count
    $ecoEndH = Invoke-Control 27901 "economy_state" @{}
    $ecoEndC = Invoke-Control 27902 "economy_state" @{}
    $metricsEnd = Invoke-Control 27901 "map_metrics" @{}

    Write-Host ("[6/6] End state: HostTick={0} ClientTick={1} | AliveCC={2} EndStatus={3} | TentHouses {4}->{5} | Zombies={6} | Gold={7}/{8} GoldProd={9}/{10}" -f `
        $ghEnd.tick, $gcEnd.tick, $ghEnd.aliveCommandCenters, $ghEnd.endStatus, $tentsBeforeSwarm, $tentsAfterSwarm, $metricsEnd.zombiesTotal, `
        $ecoEndH.gold, $ecoEndC.gold, $ecoEndH.goldProd, $ecoEndC.goldProd)

    Assert-True ($ghEnd.aliveCommandCenters -ge 1 -and -not $ghEnd.levelEnded) "Colony defeated during test (endStatus=$($ghEnd.endStatus))"
    Assert-True ($tentsAfterSwarm -lt $tentsBeforeSwarm) "Expected forward bait TentHouses to be destroyed/infected during swarm ($tentsBeforeSwarm -> $tentsAfterSwarm)"
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
    Restore-PresetSave
}

Write-Host ""
Write-Host "==================== 2P ARCHON SCENARIO DIAGNOSTICS ===================="
$anyFailed = $false
foreach ($pair in @(@("HOST", $hostLog), @("CLIENT", $clientLog))) {
    $role = $pair[0]; $p = $pair[1]
    if (-not (Test-Path $p)) { Write-Host "[$role] MISSING LOG: $p"; $anyFailed = $true; continue }
    $errs = @(Select-String -Path $p -Pattern "\[ERROR\]" -SimpleMatch)
    $hardDesync = @(Select-String -Path $p -Pattern "HARD DESYNC DETECTED")
    $resyncs = @(Select-String -Path $p -Pattern "Auto-resync triggered")
    $idDrifts = @(Select-String -Path $p -Pattern "ID COUNTER DRIFT")
    $matches = @(Select-String -Path $p -Pattern "\[StateChecksum\].*MATCH")
    $mismatches = @(Select-String -Path $p -Pattern "\[StateChecksum\].*MISMATCH|DESYNC DETECTED")
    $asyncAligns = @(Select-String -Path $p -Pattern "\[AsyncEconAlign\]|\[AsyncProdAlign\]|\[AsyncStructAlign\]")
    $softDrifts = @(Select-String -Path $p -Pattern "SOFT POS DRIFT|SOFT AGGRO")
    $transientDrifts = @(Select-String -Path $p -Pattern "TRANSIENT STATE DRIFT")
    $clientKills = @(Select-String -Path $p -Pattern "\[ClientZombieKill\] Executed")
    $infectedLogs = @(Select-String -Path $p -Pattern "Infected")

    Write-Host ("[{0}] Errors={1}, HardDesync={2}, AutoResync={3}, IdDrift={4}, ChecksumMATCH={5}, ChecksumMismatch={6}, AsyncAlign={7}, SoftDrift={8}, Transient={9}, ClientKills={10}" -f `
        $role, $errs.Count, $hardDesync.Count, $resyncs.Count, $idDrifts.Count, $matches.Count, $mismatches.Count, $asyncAligns.Count, $softDrifts.Count, $transientDrifts.Count, $clientKills.Count)
    foreach ($e in ($errs | Select-Object -First 6)) { Write-Host "   ERROR   : $($e.Line)" }
    foreach ($d in ($hardDesync | Select-Object -First 4)) { Write-Host "   HARD    : $($d.Line)" }
    foreach ($m in ($mismatches | Select-Object -First 6)) { Write-Host "   MISMATCH: $($m.Line)" }
    foreach ($r in ($resyncs | Select-Object -First 4)) { Write-Host "   RESYNC  : $($r.Line)" }
    if ($errs.Count -gt 0 -or $hardDesync.Count -gt 0 -or $resyncs.Count -gt 0 -or $idDrifts.Count -gt 0 -or $mismatches.Count -gt 0) { $anyFailed = $true }
    if ($role -eq "HOST" -and $matches.Count -eq 0) { $anyFailed = $true }
}

if ($anyFailed) {
    throw "2P Archon scenario verification failed! Check diagnostics above."
}
Write-Host "[PASS] 2P Archon sniper-clear + salary-spawn + build/demolish + bait-infection + swarm defense PASSED!"
