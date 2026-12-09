param(
    [string]$GameDir = "",
    [int]$BootTimeoutSec = 45,
    [int]$LoadTimeoutSec = 60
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
    finally {
        $client.Close()
    }
}

function Try-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{})
    try { return Invoke-Control -Port $Port -Cmd $Cmd -Params $Params }
    catch { return $null }
}

function Wait-Until {
    param([scriptblock]$Condition, [int]$TimeoutSec = 30, [int]$IntervalMs = 250, [string]$Description = "condition")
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
foreach ($sub in @("swarm_host", "swarm_client")) {
    $dir = Join-Path $shotRoot $sub
    if (Test-Path $dir) { Remove-Item "$dir\*.png" -Force -ErrorAction SilentlyContinue }
    $logFile = Join-Path $GameDir "TABCoopMod.$sub.log"
    if (Test-Path $logFile) { Remove-Item $logFile -Force -ErrorAction SilentlyContinue }
}

$exePath = Join-Path $GameDir "TheyAreBillions.exe"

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
    $psi.EnvironmentVariables.Remove("TABCOOP_TEST")
    return [System.Diagnostics.Process]::Start($psi)
}

try {
    Write-Host "[1/10] Launching Host (27921) & Client (27922)..."
    Start-TabInstance -Role "swarm_host" -Port 27921 | Out-Null
    Start-TabInstance -Role "swarm_client" -Port 27922 | Out-Null

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Both mainMenuReady" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Write-Host "[2/10] Forming loopback Co-op room and readying Client..."
    Invoke-Control 27921 "open_lobby" | Out-Null
    Invoke-Control 27921 "lobby_action" @{ action = "host_loopback" } | Out-Null
    Invoke-Control 27922 "open_lobby" | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Client probe sees host" -Condition {
        $p = Invoke-Control 27922 "lobby_action" @{ action = "probe" }
        return $p.online
    } | Out-Null
    Invoke-Control 27922 "lobby_action" @{ action = "join_loopback" } | Out-Null
    Wait-Until -TimeoutSec 15 -Description "Client joined" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        $c = Invoke-Control 27922 "lobby_state"
        return ($h.peers.Count -eq 2 -and $c.peers.Count -eq 2 -and $c.localPlayerId -eq 2)
    } | Out-Null
    Invoke-Control 27922 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart becomes true" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        return $h.canStart
    } | Out-Null

    Write-Host "[3/10] Entering Campaign Hub (with research unlocked) & launching first Swarm mission..."
    $enterRes = Invoke-Control 27921 "campaign_hub_action" @{ op = "enter_test_hub"; researchPoints = 500; unlockAllResearch = $true }
    Assert-True ($enterRes.ok) "enter_test_hub failed"

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 300 -Description "Both enter Campaign Hub" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.inCampaignHub -and $c.inCampaignHub -and -not $h.inLevel -and -not $c.inLevel)
    } | Out-Null

    $missions = (Invoke-Control 27921 "list_missions").missions
    $firstSwarm = $missions | Where-Object { $_.missionType -eq "Swarm" -and $_.hasMap } | Select-Object -First 1
    Assert-True ($null -ne $firstSwarm) "No Swarm mission found in list_missions"
    Write-Host "      Selected Swarm mission: $($firstSwarm.id) ($($firstSwarm.name))"

    $launchRes = Invoke-Control 27921 "campaign_hub_action" @{ op = "launch_mission"; mission = $firstSwarm.id }
    Assert-True ($launchRes.ok) "launch_mission(Swarm) failed"

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 400 -Description "Both enter synced Swarm mission" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.inLevel -and -not $h.inCampaignHub -and -not $h.loading -and $c.inLevel -and -not $c.inCampaignHub -and -not $c.loading)
    } | Out-Null

    Write-Host "[4/10] Verifying Swarm deployment paused lock on BOTH Host and Client..."
    $hs0 = Invoke-Control 27921 "game_state"
    $cs0 = Invoke-Control 27922 "game_state"
    Write-Host "      H0: tick=$($hs0.tick) paused=$($hs0.paused) pausedBySession=$($hs0.pausedBySession) inSwarm=$($hs0.inSwarmDeploy) ep=$($hs0.empirePoints)/$($hs0.empirePointsUsed) outpost=$($hs0.outpostId)"
    Write-Host "      C0: tick=$($cs0.tick) paused=$($cs0.paused) pausedBySession=$($cs0.pausedBySession) inSwarm=$($cs0.inSwarmDeploy) ep=$($cs0.empirePoints)/$($cs0.empirePointsUsed) outpost=$($cs0.outpostId)"
    Assert-True ($hs0.inCampaign -and $cs0.inCampaign) "Both peers must have inCampaign=true"
    Assert-True ($hs0.inSwarmDeploy -and $cs0.inSwarmDeploy) "Both peers must start with inSwarmDeploy=true (H=$($hs0.inSwarmDeploy), C=$($cs0.inSwarmDeploy))"
    Assert-True ($hs0.paused -and $hs0.pausedBySession -and $cs0.paused -and $cs0.pausedBySession) "Both peers must start paused during Swarm deployment (H.p=$($hs0.paused)/$($hs0.pausedBySession), C.p=$($cs0.paused)/$($cs0.pausedBySession))"
    Assert-True ($hs0.outpostId -gt 0 -and $cs0.outpostId -eq $hs0.outpostId) "Outpost entity must exist with matching ID on both peers"
    Assert-True ($hs0.empirePoints -gt 0 -and $hs0.empirePointsUsed -eq 0 -and $cs0.empirePointsUsed -eq 0) "EmpirePoints must initialize at 0 used"

    # Attempt unpause via PauseSyncController + wait -> tick MUST remain 0 while inSwarmDeploy=true
    Invoke-Control 27921 "request_pause" @{ paused = $false } | Out-Null
    Invoke-Control 27922 "request_pause" @{ paused = $false } | Out-Null
    Start-Sleep -Milliseconds 800
    $hsWait = Invoke-Control 27921 "game_state"
    $csWait = Invoke-Control 27922 "game_state"
    Assert-True ($hsWait.tick -eq $hs0.tick -and $csWait.tick -eq $cs0.tick) "Swarm deployment ticks must stay frozen until Start Wave (H=$($hsWait.tick), C=$($csWait.tick))"
    Assert-True ($hsWait.pausedBySession -and $csWait.pausedBySession) "PauseSyncController must not unlock pause during deployment"

    Write-Host "[5/10] Enumerating Outpost ContractEmpireArmy & ContractEmpireDefense slots..."
    $empInfo = Invoke-Control 27921 "empire_slots"
    Assert-True ($empInfo.ok) "empire_slots failed"
    $armySlot = $empInfo.slots | Where-Object { $_.isArmy -and $_.canExecute } | Select-Object -First 1
    $defSlot = $empInfo.slots | Where-Object { -not $_.isArmy -and $_.isStructure -and $_.canExecute } | Select-Object -First 1
    Assert-True ($null -ne $armySlot) "No executable ContractEmpireArmy slot found on Outpost"
    Assert-True ($null -ne $defSlot) "No executable ContractEmpireDefense slot found on Outpost"
    Write-Host "      Army slot #$($armySlot.slot): $($armySlot.entityType) ($($armySlot.empirePointsCost) EP)"
    Write-Host "      Defense slot #$($defSlot.slot): $($defSlot.entityType) ($($defSlot.empirePointsCost) EP)"

    $baseEntitiesH = Invoke-Control 27921 "list_entities" @{ onlyPlayer = $true; limit = 500 }
    $baseIds = @{}
    foreach ($e in $baseEntitiesH.entities) { $baseIds[$e.id] = $true }
    $ox = [double]$empInfo.outpostX
    $oy = [double]$empInfo.outpostY

    Write-Host "[6/10] Host + Client deploying Army units & Defense structures while Paused..."
    $spotH = Invoke-Control 27921 "find_build_spot" @{ buildingType = $defSlot.entityType; cx = $ox; cy = $oy; sizeW = [int]$defSlot.cellW; sizeH = [int]$defSlot.cellH; maxRadius = 18 }
    Assert-True ($spotH.found) "Could not find first buildable spot for $($defSlot.entityType)"
    $spotC = Invoke-Control 27922 "find_build_spot" @{ buildingType = $defSlot.entityType; cx = ($ox + 7); cy = ($oy + 7); sizeW = [int]$defSlot.cellW; sizeH = [int]$defSlot.cellH; maxRadius = 18 }
    Assert-True ($spotC.found) "Could not find second buildable spot for $($defSlot.entityType)"
    if ([Math]::Abs([double]$spotC.x - [double]$spotH.x) -lt 2.0 -and [Math]::Abs([double]$spotC.y - [double]$spotH.y) -lt 2.0) {
        $spotC = Invoke-Control 27922 "find_build_spot" @{ buildingType = $defSlot.entityType; cx = ($ox - 7); cy = ($oy - 7); sizeW = [int]$defSlot.cellW; sizeH = [int]$defSlot.cellH; maxRadius = 18 }
        Assert-True ($spotC.found) "Could not find distinct Client buildable spot"
    }

    $depDefH = Invoke-Control 27921 "invoke_empire_slot" @{ isArmy = $false; slot = [int]$defSlot.slot; x = [double]$spotH.x; y = [double]$spotH.y; sizeW = [double]$spotH.sizeW; sizeH = [double]$spotH.sizeH }
    Assert-True ($depDefH.ok) "Host ContractEmpireDefense deployment failed precheck"
    $depDefC = Invoke-Control 27922 "invoke_empire_slot" @{ isArmy = $false; slot = [int]$defSlot.slot; x = [double]$spotC.x; y = [double]$spotC.y; sizeW = [double]$spotC.sizeW; sizeH = [double]$spotC.sizeH }
    Assert-True ($depDefC.ok) "Client ContractEmpireDefense deployment failed precheck"

    # Find valid walkable unit spots near Outpost and deploy 1 unit from Host + 1 unit from Client
    $unitOffsets = @(@(3, 0), @(-3, 0), @(0, 3), @(0, -3), @(4, 4), @(-4, 4), @(4, -4), @(-4, -4), @(5, 0), @(-5, 0))
    $depArmyH = $null
    $usedOffIdx = -1
    for ($i = 0; $i -lt $unitOffsets.Count; $i++) {
        $ux = $ox + $unitOffsets[$i][0]
        $uy = $oy + $unitOffsets[$i][1]
        $tryH = Invoke-Control 27921 "invoke_empire_slot" @{ isArmy = $true; slot = [int]$armySlot.slot; x = $ux; y = $uy }
        if ($tryH.ok) { $depArmyH = $tryH; $usedOffIdx = $i; break }
    }
    Assert-True ($null -ne $depArmyH) "Host ContractEmpireArmy deployment failed on all offsets around Outpost"

    $depArmyC = $null
    for ($i = 0; $i -lt $unitOffsets.Count; $i++) {
        if ($i -eq $usedOffIdx) { continue }
        $ux = $ox + $unitOffsets[$i][0]
        $uy = $oy + $unitOffsets[$i][1]
        $tryC = Invoke-Control 27922 "invoke_empire_slot" @{ isArmy = $true; slot = [int]$armySlot.slot; x = $ux; y = $uy }
        if ($tryC.ok) { $depArmyC = $tryC; break }
    }
    Assert-True ($null -ne $depArmyC) "Client ContractEmpireArmy deployment failed on all offsets around Outpost"

    $expectedEpUsed = ([int]$defSlot.empirePointsCost * 2) + ([int]$armySlot.empirePointsCost * 2)
    Wait-Until -TimeoutSec 12 -IntervalMs 200 -Description "Both peers sync all 4 paused Swarm deployments (EP=$expectedEpUsed)" -Condition {
        $h = Invoke-Control 27921 "game_state"
        $c = Invoke-Control 27922 "game_state"
        return ($h.empirePointsUsed -eq $expectedEpUsed -and $c.empirePointsUsed -eq $expectedEpUsed -and $h.playerEntityCount -eq $c.playerEntityCount)
    } | Out-Null

    $entH = Invoke-Control 27921 "list_entities" @{ onlyPlayer = $true; limit = 500 }
    $entC = Invoke-Control 27922 "list_entities" @{ onlyPlayer = $true; limit = 500 }
    Assert-True ($entH.count -eq $entC.count -and $entH.count -ge ($baseEntitiesH.count + 4)) "Expected >= +4 synced player entities (H=$($entH.count), C=$($entC.count), base=$($baseEntitiesH.count))"

    $idsH = @($entH.entities | ForEach-Object { $_.id })
    $idsC = @($entC.entities | ForEach-Object { $_.id })
    Assert-True ((Compare-Object $idsH $idsC).Count -eq 0) "Entity IDs diverge between Host and Client after Swarm deployment!"

    $newMovableUnit = $entH.entities | Where-Object { (-not $baseIds.ContainsKey($_.id)) -and $_.movable } | Select-Object -First 1
    Assert-True ($null -ne $newMovableUnit) "Could not locate newly spawned Army unit in entity list"
    Write-Host "      Synced EP used=$expectedEpUsed, new entities matched identically across peers! Sample unit ID=$($newMovableUnit.id)"

    Invoke-Control 27921 "screenshot" @{ tag = "01_swarm_deploy_host" } | Out-Null
    Invoke-Control 27922 "screenshot" @{ tag = "01_swarm_deploy_client" } | Out-Null

    Write-Host "[7/10] Testing Destroy refund synchronization during paused deployment..."
    Invoke-Control 27921 "issue_command" @{ type = 1; commandName = "ZX.Commands.Destroy"; ids = @([uint64]$newMovableUnit.id) } | Out-Null
    $expectedAfterDestroy = $expectedEpUsed - [int]$armySlot.empirePointsCost
    Wait-Until -TimeoutSec 10 -IntervalMs 200 -Description "Destroy refund syncs to EP=$expectedAfterDestroy on both peers" -Condition {
        $h = Invoke-Control 27921 "game_state"
        $c = Invoke-Control 27922 "game_state"
        return ($h.empirePointsUsed -eq $expectedAfterDestroy -and $c.empirePointsUsed -eq $expectedAfterDestroy -and $h.playerEntityCount -eq $c.playerEntityCount)
    } | Out-Null

    Write-Host "[8/10] Client triggering Start Wave button + confirming modal -> verifying lockstep wave start..."
    $startRes = Invoke-Control 27922 "start_swarm_wave"
    Assert-True ($startRes.ok) "start_swarm_wave on Client returned ok=false"
    Wait-Until -TimeoutSec 8 -Description "Client Start Wave confirmation modal opens" -Condition {
        $c = Invoke-Control 27922 "game_state"
        return $c.inModal
    } | Out-Null
    $hsDuringModal = Invoke-Control 27921 "game_state"
    Assert-True ($hsDuringModal.inSwarmDeploy -and $hsDuringModal.pausedBySession) "Host must remain paused in deployment while Client modal is open"

    $confRes = Invoke-Control 27922 "lobby_action" @{ action = "confirm_modal" }
    Assert-True ($confRes.ok) "confirm_modal on Client Start Wave dialog failed"

    Wait-Until -TimeoutSec 12 -IntervalMs 200 -Description "Both peers complete Swarm deployment & unpause together" -Condition {
        $h = Invoke-Control 27921 "game_state"
        $c = Invoke-Control 27922 "game_state"
        return (-not $h.inSwarmDeploy -and -not $c.inSwarmDeploy -and -not $h.paused -and -not $c.paused -and -not $h.pausedBySession -and -not $c.pausedBySession)
    } | Out-Null

    Wait-Until -TimeoutSec 15 -IntervalMs 250 -Description "Both peers advance active Swarm wave >= 45 ticks cleanly" -Condition {
        $h = Invoke-Control 27921 "game_state"
        $c = Invoke-Control 27922 "game_state"
        return ($h.tick -ge 45 -and $c.tick -ge 45)
    } | Out-Null
    $hsLive = Invoke-Control 27921 "game_state"
    $csLive = Invoke-Control 27922 "game_state"
    Write-Host "      Swarm wave running cleanly! HostTick=$($hsLive.tick), ClientTick=$($csLive.tick)"
    Invoke-Control 27921 "screenshot" @{ tag = "02_swarm_live_host" } | Out-Null
    Invoke-Control 27922 "screenshot" @{ tag = "02_swarm_live_client" } | Out-Null

    Write-Host "[9/10] Exiting Swarm mission back to Hub & Main Menu..."
    $exitRes = Invoke-Control 27921 "campaign_hub_action" @{ op = "exit_level_to_hub"; save = $false }
    Assert-True ($exitRes.ok) "exit_level_to_hub failed"
    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 400 -Description "Both return to Campaign Hub" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.inCampaignHub -and -not $h.inLevel -and $c.inCampaignHub -and -not $c.inLevel)
    } | Out-Null

    Invoke-Control 27921 "campaign_hub_action" @{ op = "return_to_main_menu" } | Out-Null
    Wait-Until -TimeoutSec 25 -IntervalMs 350 -Description "Both return cleanly to Lobby" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.onMainMenu -and $c.onMainMenu -and $h.lobbyWindowOpen -and $c.lobbyWindowOpen)
    } | Out-Null

    Write-Host "[10/10] Checking logs & clean Saves directory..."
    $saves = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Saves"
    Start-Sleep -Milliseconds 300
    $leakedTemp = Get-ChildItem $saves -Filter "__tabcoop_tmp_*" -ErrorAction SilentlyContinue
    Assert-True ($null -eq $leakedTemp -or $leakedTemp.Count -eq 0) "Leaked __tabcoop_tmp_* files in Saves"

    foreach ($sub in @("swarm_host", "swarm_client")) {
        $logPath = Join-Path $GameDir "TABCoopMod.$sub.log"
        Assert-True (Test-Path $logPath) "Missing log $logPath"
        $raw = Get-Content $logPath -Raw
        Assert-True ($raw -match "ALL BINDINGS VERIFIED SUCCESSFULLY \(0 missing") "$sub missing GameBridge bindings!"
        Assert-True ($raw -match "failed-tolerant=0") "$sub Harmony patch tolerance failure!"
        Assert-True (-not ($raw -match "DESYNC DETECTED")) "$sub detected DESYNC!"
        $errLines = ($raw -split "`n") | Where-Object { $_ -match "\[ERROR\]" }
        Assert-True ($errLines.Count -eq 0) "$sub logged $($errLines.Count) ERROR lines: $($errLines | Select-Object -First 3)"
    }

    Write-Host ""
    Write-Host "ALL CAMPAIGN SWARM CO-OP CHECKS PASSED!"
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
}
