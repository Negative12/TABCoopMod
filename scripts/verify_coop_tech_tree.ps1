param(
    [string]$GameDir = "",
    [int]$BootTimeoutSec = 45,
    [int]$LoadTimeoutSec = 100
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir

$CMD_GRID_MOBILITY    = 0x6C4A1001
$CMD_SHOCK_SUPPRESS   = 0x6C4A1002
$CMD_MECH_OIL         = 0x6C4A1003
$CMD_ACID_COATING     = 0x6C4A1004

function Invoke-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{})
    $client = New-Object System.Net.Sockets.TcpClient
    $client.ReceiveTimeout = 10000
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
    param([scriptblock]$Condition, [int]$TimeoutSec = 40, [int]$IntervalMs = 250, [string]$Description = "condition")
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

function Assert-Near {
    param([double]$Actual, [double]$Expected, [double]$Tol, [string]$Message)
    if ([Math]::Abs($Actual - $Expected) -gt $Tol) {
        throw "ASSERT NEAR FAILED: $Message (actual=$Actual, expected=$Expected, tol=$Tol)"
    }
}

function Pause-Synced {
    param([int]$TimeoutSec = 15)
    Invoke-Control 27901 "set_paused" @{ paused = $true } | Out-Null
    Wait-Until -TimeoutSec $TimeoutSec -Description "Host & Client paused" -Condition {
        $h = Invoke-Control 27901 "game_state"
        $c = Invoke-Control 27902 "game_state"
        return ($h.paused -and $c.paused)
    } | Out-Null
}

function Resume-Synced {
    param([int]$TimeoutSec = 15)
    Invoke-Control 27901 "set_paused" @{ paused = $false } | Out-Null
    Wait-Until -TimeoutSec $TimeoutSec -Description "Host & Client resumed" -Condition {
        $h = Invoke-Control 27901 "game_state"
        $c = Invoke-Control 27902 "game_state"
        return ((-not $h.paused) -and (-not $c.paused))
    } | Out-Null
}

function Grant-Synced {
    param([int]$PlayerId, [int]$Gold = 0, [int]$Wood = 0, [int]$Stone = 0, [int]$Iron = 0, [int]$Oil = 0, [int]$ExtraStorage = 0, [int]$ExtraWorkers = 0, [int]$ExtraEnergy = 0, [int]$ExtraFood = 0, [int]$ExtraColonists = 0)
    Pause-Synced
    $p = @{ playerId = $PlayerId; gold = $Gold; wood = $Wood; stone = $Stone; iron = $Iron; oil = $Oil; extraStorage = $ExtraStorage; extraWorkers = $ExtraWorkers; extraEnergy = $ExtraEnergy; extraFood = $ExtraFood; extraColonists = $ExtraColonists }
    $rH = Invoke-Control 27901 "test_grant_resources" $p
    Invoke-Control 27902 "test_grant_resources" $p | Out-Null
    if ($rH -and $rH.players) {
        $pl = $rH.players | Where-Object { [int]$_.playerId -eq $PlayerId } | Select-Object -First 1
        if ($pl) {
            Write-Host ("   [Grant P{0}] G={1} W={2} S={3} I={4} O={5} Stor={6} Work={7} Food={8} Eng={9}" -f $PlayerId, $pl.gold, $pl.wood, $pl.stone, $pl.iron, $pl.oil, $pl.storage, $pl.workersFree, $pl.foodFree, $pl.energyFree)
        }
    }
    Resume-Synced
}

function Dismiss-WonderModals {
    Start-Sleep -Milliseconds 400
    for ($i = 0; $i -lt 4; $i++) {
        $lh = Try-Control 27901 "lobby_state"
        $lc = Try-Control 27902 "lobby_state"
        $any = $false
        if ($lh -and $lh.anyModalOpen) { Invoke-Control 27901 "lobby_action" @{ action = "close_top_modal" } | Out-Null; $any = $true }
        if ($lc -and $lc.anyModalOpen) { Invoke-Control 27902 "lobby_action" @{ action = "close_top_modal" } | Out-Null; $any = $true }
        if (-not $any) { break }
        Start-Sleep -Milliseconds 200
    }
}

function ForcePlace-NearCc {
    param([int]$Port, [int]$PlayerId, [uint64]$BuilderId, [int]$Cx, [int]$Cy, [string]$BuildingType, [int]$SizeW = 3, [int]$SizeH = 3)
    $shortType = $BuildingType -replace "^ZX\.Entities\.", ""
    $before = (Invoke-Control $Port "list_entities" @{ typeContains = $shortType; onlyPlayer = $true; limit = 100 }).entities
    $beforeIds = @{}
    foreach ($b in $before) { $beforeIds[$b.id] = $true }
    $spot = Invoke-Control $Port "find_build_spot" @{ buildingType = $BuildingType; cx = $Cx; cy = $Cy; sizeW = $SizeW; sizeH = $SizeH; maxRadius = 60 }
    if (-not ($spot -and $spot.found)) {
        # Expand powered grid outward with Tesla Towers in 4 directions, then retry find_build_spot
        foreach ($off in @(@(10,0), @(-10,0), @(0,10), @(0,-10), @(10,10), @(-10,-10))) {
            $tSpot = Invoke-Control $Port "find_build_spot" @{ buildingType = "ZX.Entities.EnergyWoodTower"; cx = ($Cx + $off[0]); cy = ($Cy + $off[1]); sizeW = 1; sizeH = 1; maxRadius = 12 }
            if ($tSpot -and $tSpot.found) {
                Invoke-Control $Port "force_place_building" @{ buildingType = "ZX.Entities.EnergyWoodTower"; playerId = $PlayerId; builderId = $BuilderId; x = $tSpot.x; y = $tSpot.y; sizeW = 1; sizeH = 1; fastInn = $true } | Out-Null
                Start-Sleep -Milliseconds 350
            }
            $spot = Invoke-Control $Port "find_build_spot" @{ buildingType = $BuildingType; cx = $Cx; cy = $Cy; sizeW = $SizeW; sizeH = $SizeH; maxRadius = 60 }
            if ($spot -and $spot.found) { break }
        }
    }
    Assert-True ($spot -and $spot.found) "find_build_spot failed for $BuildingType near ($Cx,$Cy)"
    $useW = if ($spot.PSObject.Properties["sizeW"]) { [int]$spot.sizeW } else { $SizeW }
    $useH = if ($spot.PSObject.Properties["sizeH"]) { [int]$spot.sizeH } else { $SizeH }
    Invoke-Control $Port "force_place_building" @{ buildingType = $BuildingType; playerId = $PlayerId; builderId = $BuilderId; x = $spot.x; y = $spot.y; sizeW = $useW; sizeH = $useH; fastInn = $true } | Out-Null
    $newEnt = Wait-Until -TimeoutSec 15 -IntervalMs 200 -Description "$shortType placed for P$PlayerId" -Condition {
        $after = (Invoke-Control $Port "list_entities" @{ typeContains = $shortType; onlyPlayer = $true; limit = 100 }).entities
        $found = $after | Where-Object { -not $beforeIds.ContainsKey($_.id) } | Select-Object -First 1
        return $found
    }
    if ($BuildingType -match "TheTransmutator|TheAcademy|TheSpire|TheBeholder|TheCrystalPalace|TheVictorious") {
        Dismiss-WonderModals
    }
    return $newEnt
}

function Verify-BuildingCommandsNoCollision {
    param([int]$Port, [uint64]$BuildingId, [int]$ExpectedCustomCmdId, [string]$Label)
    $diag = Invoke-Control $Port "coop_tech_diag" @{ inspectBuildingId = $BuildingId }
    $cmds = @($diag.buildingCommands)
    $custom = $cmds | Where-Object { [int]$_.id -eq $ExpectedCustomCmdId } | Select-Object -First 1
    Assert-True ($null -ne $custom) "$Label missing custom tech 0x$($ExpectedCustomCmdId.ToString('X'))"
    Assert-True ([bool]$custom.visible) "$Label custom tech '$($custom.title)' should be visible"
    $cPos = [int]$custom.panelPosition
    Assert-True ($cPos -ge 0 -and $cPos -le 13) "$Label custom tech PanelPosition=$cPos out of 0..13"
    if ($cPos -gt 0) {
        $colliders = $cmds | Where-Object { ([int]$_.id -ne $ExpectedCustomCmdId) -and ([bool]$_.visible) -and ([int]$_.panelPosition -eq $cPos) }
        Assert-True (@($colliders).Count -eq 0) "$Label PanelPosition=$cPos collides with $(($colliders | ForEach-Object { $_.title }) -join ',')"
    } else {
        $visFixed = @($cmds | Where-Object { ([int]$_.id -ne $ExpectedCustomCmdId) -and ([bool]$_.visible) -and ([int]$_.panelPosition -ge 1) } | ForEach-Object { [int]$_.panelPosition } | Select-Object -Unique)
        Assert-True ($visFixed.Count -lt 15) "$Label auto-slot (PanelPosition=0) has no free visible slot (occupied=$($visFixed.Count)/15)"
    }
    Write-Host ("   [UI OK] {0}: '{1}' at PanelPosition={2} (visible={3}, canExecute={4}, err='{5}')" -f $Label, $custom.title, $cPos, $custom.visible, $custom.canExecute, $custom.error)
    return $custom
}

function Research-CustomTech {
    param([uint64]$BuildingId, [int]$CmdId, [string]$DiagFlag, [string]$Label)
    Grant-Synced -PlayerId 1 -Gold 5000 -Wood 200 -Stone 200 -Iron 200
    Write-Host "   Researching $Label (0x$($CmdId.ToString('X'))) on building $BuildingId..."
    Invoke-Control 27901 "issue_command" @{ type = 1; playerId = 1; commandId = $CmdId; ids = @($BuildingId) } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 15.0 } | Out-Null
    Wait-Until -TimeoutSec 60 -IntervalMs 250 -Description "$Label research completes on Host & Client" -Condition {
        $dH = Invoke-Control 27901 "coop_tech_diag"
        $dC = Invoke-Control 27902 "coop_tech_diag"
        return ([bool]$dH.$DiagFlag -and [bool]$dC.$DiagFlag)
    } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 1.0 } | Out-Null
    Write-Host "   [PASS] $Label unlocked on BOTH Host & Client!"
}

function Start-TabInstance {
    param([string]$Role, [int]$Port, [string]$AutoSave = "")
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
    if ($AutoSave) {
        $psi.EnvironmentVariables["TABCOOP_AUTO_LOAD_SAVE"] = $AutoSave
    } else {
        $psi.EnvironmentVariables.Remove("TABCOOP_AUTO_LOAD_SAVE")
    }
    $psi.EnvironmentVariables.Remove("TABCOOP_TEST")
    return [System.Diagnostics.Process]::Start($psi)
}

function Stop-AllGames {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
}

$exePath = Join-Path $GameDir "TheyAreBillions.exe"
$savesDir = Join-Path $env:USERPROFILE "Documents\My Games\They Are Billions\Saves"
$shotRoot = Join-Path (Get-Location) "tabcoop_shots"

Stop-AllGames
Get-ChildItem -Path $savesDir -Filter "tabcoop_tech_verify*" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
foreach ($sub in @("tech_host", "tech_client", "tech_archon_host", "tech_archon_client")) {
    $dir = Join-Path $shotRoot $sub
    if (Test-Path $dir) { Remove-Item "$dir\*.png" -Force -ErrorAction SilentlyContinue }
    $logFile = Join-Path $GameDir "TABCoopMod.$sub.log"
    if (Test-Path $logFile) { Remove-Item $logFile -Force -ErrorAction SilentlyContinue }
}

try {
    # =========================================================================
    # SUITE A: Multi-Faction Balanced Two-Instance End-to-End Lockstep Test
    # =========================================================================
    Write-Host "`n=== SUITE A: Multi-Faction Balanced Two-Instance Verification ==="
    $hostProc = Start-TabInstance -Role "tech_host" -Port 27901
    Start-Sleep -Milliseconds 1500
    $clientProc = Start-TabInstance -Role "tech_client" -Port 27902

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Host & Client mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "toggle_game_mode" } | Out-Null
    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null
    Wait-Until -TimeoutSec 15 -Description "Client joined MultiFaction" -Condition {
        $c = Invoke-Control 27902 "lobby_state"
        return ($c.peers.Count -eq 2 -and $c.coopGameMode -eq "MultiFaction")
    } | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart" -Condition { (Invoke-Control 27901 "lobby_state").canStart } | Out-Null

    Invoke-Control 27901 "lobby_action" @{ action = "open_new_survival" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Save name InputBox open" -Condition {
        $s = Invoke-Control 27901 "lobby_state"
        return ($s.anyModalOpen -and -not $s.lobbyWindowOpen -and $s.modalHasEditBox)
    } | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "confirm_modal"; inputText = "tabcoop_tech_verify" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "New Survival config open" -Condition {
        $s = Try-Control 27901 "lobby_state"
        return ($s -and $s.anyModalOpen -and -not $s.lobbyWindowOpen -and -not $s.modalHasEditBox)
    } | Out-Null
    Start-Sleep -Milliseconds 150
    Invoke-Control 27901 "lobby_action" @{ action = "confirm_modal" } | Out-Null

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both in synced MultiFaction Balanced level" -Condition {
        $lh = Try-Control 27901 "lobby_state"
        $lc = Try-Control 27902 "lobby_state"
        if ($lh -and -not $lh.inLevel) { Try-Control 27901 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        if ($lc -and -not $lc.inLevel) { Try-Control 27902 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        if (-not ($lh -and $lc -and $lh.inLevel -and -not $lh.loading -and $lc.inLevel -and -not $lc.loading)) { return $false }
        $h = Try-Control 27901 "game_state"
        $c = Try-Control 27902 "game_state"
        return ($h -and $c -and (-not $h.paused) -and (-not $c.paused) -and $h.tick -ge 5 -and $c.tick -ge 5)
    } | Out-Null

    Invoke-Control 27901 "set_cc_invuln" @{ enabled = $true } | Out-Null
    Invoke-Control 27902 "set_cc_invuln" @{ enabled = $true } | Out-Null

    $d0H = Invoke-Control 27901 "coop_tech_diag" @{ dumpVenomAttack = $true }
    $d0C = Invoke-Control 27902 "coop_tech_diag"
    Write-Host "   [Baseline] Zombie attack commands: $($d0H.zombieAttackCmds -join ', ')"
    Assert-True ([bool]$d0H.featureEnabled -and [bool]$d0C.featureEnabled) "IsFeatureEnabled must be true in MF Balanced"
    Assert-True ($d0H.balancePreset -eq "Balanced") "Expected Balanced preset, got $($d0H.balancePreset)"
    Write-Host "   [PASS] Scope Gate active on Host & Client (MF Balanced, ModCreated=True)"

    # Locate P1 & P2 CCs and starting Rangers
    $ccs = (Invoke-Control 27901 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true; limit = 10 }).entities
    $cc1 = $ccs | Where-Object { $_.owner -eq 1 } | Select-Object -First 1
    $cc2 = $ccs | Where-Object { $_.owner -eq 2 } | Select-Object -First 1
    Assert-True ($null -ne $cc1 -and $null -ne $cc2) "Could not locate P1 and P2 CommandCenters"
    $rangers = (Invoke-Control 27901 "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 30 }).entities
    $ranger1 = $rangers | Where-Object { $_.owner -eq 1 } | Select-Object -First 1
    $ranger2 = $rangers | Where-Object { $_.owner -eq 2 } | Select-Object -First 1
    Assert-True ($null -ne $ranger1 -and $null -ne $ranger2) "Could not locate P1 and P2 Rangers"

    # Measure baseline Ranger1 speed inside P1 energy grid BEFORE GridMobility
    $spdBefore = Invoke-Control 27901 "coop_tech_diag" @{ probeUnitId = $ranger1.id }
    $baseSpd = [double]$spdBefore.unitComputedSpeed
    Write-Host ("   [Speed Baseline] P1 Ranger {0} at ({1},{2}) inDetGrid={3} speed={4:F4}" -f $ranger1.id, $spdBefore.unitCellX, $spdBefore.unitCellY, $spdBefore.unitInDetEnergyGrid, $baseSpd)
    Assert-True ([bool]$spdBefore.unitInDetEnergyGrid) "P1 starting Ranger should be inside deterministic energy grid"
    Assert-True ($baseSpd -gt 0.1) "P1 Ranger baseline speed should be > 0"

    # Grant ample resources to P1 & P2 (never add ExtraColonists so no Mayor modal auto-pauses; keep stocks below storage cap!)
    Grant-Synced -PlayerId 1 -Gold 12000 -Wood 400 -Stone 400 -Iron 400 -Oil 200 -ExtraStorage 1000 -ExtraWorkers 2000 -ExtraEnergy 2000 -ExtraFood 2000
    Grant-Synced -PlayerId 2 -Gold 6000 -Wood 250 -Stone 250 -Iron 250 -Oil 100 -ExtraStorage 500 -ExtraWorkers 500 -ExtraEnergy 500 -ExtraFood 500
    # Also verify Client-initiated pause & resume works cleanly in Multi-Faction mode!
    Invoke-Control 27902 "set_paused" @{ paused = $true } | Out-Null
    Wait-Until -TimeoutSec 15 -Description "Client-initiated pause settles on Host & Client" -Condition {
        $h = Invoke-Control 27901 "game_state"; $c = Invoke-Control 27902 "game_state"
        return ($h.paused -and $c.paused)
    } | Out-Null
    Invoke-Control 27902 "set_paused" @{ paused = $false } | Out-Null
    Wait-Until -TimeoutSec 15 -Description "Client-initiated resume unpauses Host & Client cleanly" -Condition {
        $h = Invoke-Control 27901 "game_state"; $c = Invoke-Control 27902 "game_state"
        return ((-not $h.paused) -and (-not $c.paused))
    } | Out-Null
    Write-Host "   [PASS] Host & Client pause/resume round-trip verified deadlock-free!"

    # Place buildings for P1 (without StoneWorkshop first so we verify GridMobility prereq gate!)
    $sc1 = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.SoldiersCenter" -SizeW 3 -SizeH 3
    $sc2 = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.SoldiersCenter" -SizeW 3 -SizeH 3
    $foundry1 = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.Foundry" -SizeW 4 -SizeH 4
    $auc1 = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.AdvancedUnitCenter" -SizeW 3 -SizeH 3
    $trans1 = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.TheTransmutator" -SizeW 5 -SizeH 5
    $shock1 = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.ShockingTower" -SizeW 2 -SizeH 2
    $wall1 = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.WallStone" -SizeW 1 -SizeH 1

    # 1. Verify UI PanelPositions & prerequisites BEFORE prerequisites are met
    Write-Host "   [Check 1] Inspecting UI PanelPositions & prerequisite gates on all 4 buildings..."
    $gmPre = Verify-BuildingCommandsNoCollision -Port 27901 -BuildingId $sc1.id -ExpectedCustomCmdId $CMD_GRID_MOBILITY -Label "SoldiersCenter (pre-StoneWorkshop)"
    Assert-True (-not [bool]$gmPre.canExecute) "GridMobility MUST be blocked before StoneWorkshop"

    $dFndPre = Invoke-Control 27901 "coop_tech_diag" @{ inspectBuildingId = $foundry1.id }
    $fndDump = (@($dFndPre.buildingCommands) | Sort-Object panelPosition | ForEach-Object { "p$($_.panelPosition):$($_.type)(vis=$($_.visible))" }) -join ", "
    Write-Host "   [Foundry Cmds] $fndDump"
    $ssPre = @($dFndPre.buildingCommands) | Where-Object { [int]$_.id -eq $CMD_SHOCK_SUPPRESS } | Select-Object -First 1
    Assert-True ($null -ne $ssPre -and (-not [bool]$ssPre.visible)) "ShockSuppression MUST remain hidden before TechShockingTower so the full 15-slot Foundry panel has zero collision"
    Write-Host ("   [UI OK] Foundry (pre-TechShockingTower): '电磁压制' hidden (PanelPosition={0}) -> zero collision" -f $ssPre.panelPosition)

    $oilPre = Verify-BuildingCommandsNoCollision -Port 27901 -BuildingId $auc1.id -ExpectedCustomCmdId $CMD_MECH_OIL -Label "AdvancedUnitCenter"
    Assert-True ([bool]$oilPre.canExecute) "MechOilEfficiency should be ready to research immediately on AdvancedUnitCenter"

    $acidPre = Verify-BuildingCommandsNoCollision -Port 27901 -BuildingId $trans1.id -ExpectedCustomCmdId $CMD_ACID_COATING -Label "TheTransmutator"
    Assert-True ([bool]$acidPre.canExecute) "AcidResistantCoating should be ready to research immediately on TheTransmutator"

    # Capture HUD screenshots of buildings with custom tech buttons visible!
    foreach ($item in @(
        @{ id = $sc1.id; tag = "hud_soldiers_center" },
        @{ id = $auc1.id; tag = "hud_advanced_unit_center" },
        @{ id = $trans1.id; tag = "hud_the_transmutator" }
    )) {
        Invoke-Control 27901 "lobby_action" @{ action = "test_select"; entityId = $item.id } | Out-Null
        Start-Sleep -Milliseconds 300
        Invoke-Control 27901 "screenshot" @{ tag = $item.tag } | Out-Null
    }

    # Place StoneWorkshop & research TechShockingTower to unlock prerequisites
    $sw1 = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.StoneWorkshop" -SizeW 4 -SizeH 4
    $gmReady = Verify-BuildingCommandsNoCollision -Port 27901 -BuildingId $sc1.id -ExpectedCustomCmdId $CMD_GRID_MOBILITY -Label "SoldiersCenter (post-StoneWorkshop)"
    Assert-True ([bool]$gmReady.canExecute) "GridMobility should become executable once StoneWorkshop is built"

    # Anti-duplicate research check: start GridMobility on sc1, verify sc2 blocks it while in progress!
    Invoke-Control 27901 "issue_command" @{ type = 1; playerId = 1; commandId = $CMD_GRID_MOBILITY; ids = @($sc1.id) } | Out-Null
    Wait-Until -TimeoutSec 10 -IntervalMs 150 -Description "sc2 detects GridMobility already in progress on sc1" -Condition {
        $d2 = Invoke-Control 27901 "coop_tech_diag" @{ inspectBuildingId = $sc2.id }
        $c2 = $d2.buildingCommands | Where-Object { [int]$_.id -eq $CMD_GRID_MOBILITY } | Select-Object -First 1
        return ($null -ne $c2 -and (-not [bool]$c2.canExecute))
    } | Out-Null
    Write-Host "   [PASS] Anti-duplicate research gate blocked 2nd SoldiersCenter while 1st is researching!"

    # Finish GridMobility
    Invoke-Control 27901 "set_game_speed" @{ speed = 15.0 } | Out-Null
    Wait-Until -TimeoutSec 60 -IntervalMs 250 -Description "GridMobility completes on Host & Client" -Condition {
        $dH = Invoke-Control 27901 "coop_tech_diag"
        $dC = Invoke-Control 27902 "coop_tech_diag"
        return ([bool]$dH.p1GridMobility -and [bool]$dC.p1GridMobility)
    } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 1.0 } | Out-Null
    Write-Host "   [PASS] GridMobility unlocked on BOTH Host & Client!"

    # Verify +15% speed on P1 Ranger inside grid, and P2 Ranger unchanged!
    $spd15H = Invoke-Control 27901 "coop_tech_diag" @{ probeUnitId = $ranger1.id }
    $spd15C = Invoke-Control 27902 "coop_tech_diag" @{ probeUnitId = $ranger1.id }
    $spdP2  = Invoke-Control 27901 "coop_tech_diag" @{ probeUnitId = $ranger2.id }
    Write-Host ("   [Speed +15%] P1 Host={0:F4} Client={1:F4} (expected {2:F4}); P2={3:F4}" -f $spd15H.unitComputedSpeed, $spd15C.unitComputedSpeed, ($baseSpd * 1.15), $spdP2.unitComputedSpeed)
    Assert-Near ([double]$spd15H.unitComputedSpeed) ($baseSpd * 1.15) 0.02 "Host P1 Ranger speed should be +15%"
    Assert-Near ([double]$spd15C.unitComputedSpeed) ($baseSpd * 1.15) 0.02 "Client P1 Ranger speed should be +15%"
    Assert-Near ([double]$spdP2.unitComputedSpeed) $baseSpd 0.02 "P2 Ranger speed must stay at +0%"

    # Research TechShockingTower on StoneWorkshop (vanilla location), then verify & research ShockSuppression on Foundry
    $fsPre = Invoke-Control 27901 "faction_state"
    $prevTechs = [int](($fsPre.players | Where-Object { $_.playerId -eq 1 }).onlyOneCmdCount)
    Invoke-Control 27901 "issue_command" @{ type = 1; playerId = 1; commandName = "ZX.Commands.TechShockingTower"; ids = @($sw1.id) } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 15.0 } | Out-Null
    Wait-Until -TimeoutSec 60 -IntervalMs 250 -Description "TechShockingTower completes on StoneWorkshop" -Condition {
        $fsNow = Invoke-Control 27901 "faction_state"
        return ([int](($fsNow.players | Where-Object { $_.playerId -eq 1 }).onlyOneCmdCount) -gt $prevTechs)
    } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 1.0 } | Out-Null

    $ssReady = Verify-BuildingCommandsNoCollision -Port 27901 -BuildingId $foundry1.id -ExpectedCustomCmdId $CMD_SHOCK_SUPPRESS -Label "Foundry (post-TechShockingTower)"
    Assert-True ([bool]$ssReady.canExecute) "ShockSuppression should become executable after TechShockingTower"
    Invoke-Control 27901 "lobby_action" @{ action = "test_select"; entityId = $foundry1.id } | Out-Null
    Start-Sleep -Milliseconds 300
    Invoke-Control 27901 "screenshot" @{ tag = "hud_foundry_post_shocktech" } | Out-Null

    # Top up Gold & materials before researching the remaining 3 techs + training mechanical units
    Grant-Synced -PlayerId 1 -Gold 12000 -Wood 400 -Stone 400 -Iron 400 -Oil 100

    # Research remaining 3 custom techs!
    Research-CustomTech -BuildingId $foundry1.id -CmdId $CMD_SHOCK_SUPPRESS -DiagFlag "p1ShockSuppression" -Label "Electromagnetic Suppression"
    Research-CustomTech -BuildingId $auc1.id -CmdId $CMD_MECH_OIL -DiagFlag "p1MechOilEfficiency" -Label "Oil Conservation"
    Research-CustomTech -BuildingId $trans1.id -CmdId $CMD_ACID_COATING -DiagFlag "p1AcidResistantCoating" -Label "Acid-Resistant Coating"

    # Verify P2 still has ALL 4 false (per-faction independence)
    $dAfter4 = Invoke-Control 27901 "coop_tech_diag"
    Assert-True ((-not $dAfter4.p2GridMobility) -and (-not $dAfter4.p2ShockSuppression) -and (-not $dAfter4.p2MechOilEfficiency) -and (-not $dAfter4.p2AcidResistantCoating)) "P2 must NOT inherit P1's custom techs"
    Write-Host "   [PASS] Per-faction independence verified: P1=4/4, P2=0/4!"

    # 2. Verify Acid-Resistant Coating (-40% multiplicative on P1 unit & building; 0% on P2 unit)
    Write-Host "   [Check 2] Verifying Acid-Resistant Coating (-40% ZombieVenom resistance)..."
    Pause-Synced
    $vP1UnitH = Invoke-Control 27901 "coop_tech_diag" @{ testVenomTargetId = $ranger1.id; testVenomDamage = 50 }
    $vP1UnitC = Invoke-Control 27902 "coop_tech_diag" @{ testVenomTargetId = $ranger1.id; testVenomDamage = 50 }
    $vP1WallH = Invoke-Control 27901 "coop_tech_diag" @{ testVenomTargetId = $wall1.id; testVenomDamage = 100 }
    $vP1WallC = Invoke-Control 27902 "coop_tech_diag" @{ testVenomTargetId = $wall1.id; testVenomDamage = 100 }
    $vP2UnitH = Invoke-Control 27901 "coop_tech_diag" @{ testVenomTargetId = $ranger2.id; testVenomDamage = 50 }
    $vP2UnitC = Invoke-Control 27902 "coop_tech_diag" @{ testVenomTargetId = $ranger2.id; testVenomDamage = 50 }
    Resume-Synced
    Write-Host ("   [Venom] P1 Ranger(50->actual {0}/{1}), P1 WallStone(100->actual {2}/{3}), P2 Ranger(50->actual {4}/{5})" -f $vP1UnitH.venomActualDamage, $vP1UnitC.venomActualDamage, $vP1WallH.venomActualDamage, $vP1WallC.venomActualDamage, $vP2UnitH.venomActualDamage, $vP2UnitC.venomActualDamage)
    Assert-True ([int]$vP1UnitH.venomActualDamage -eq 30 -and [int]$vP1UnitC.venomActualDamage -eq 30) "P1 Ranger venom damage 50 must reduce by 40% to 30"
    Assert-True ([int]$vP1WallH.venomActualDamage -eq 60 -and [int]$vP1WallC.venomActualDamage -eq 60) "P1 WallStone venom damage 100 must reduce by 40% to 60"
    Assert-True ([int]$vP2UnitH.venomActualDamage -eq 50 -and [int]$vP2UnitC.venomActualDamage -eq 50) "P2 Ranger (no tech) must take full 50 venom damage"
    Write-Host "   [PASS] Acid-Resistant Coating exact -40% verified on unit & building!"

    # 3. Verify Oil Conservation (exact Ceil(raw/2) aggregation for queued + alive + 8h step)
    Write-Host "   [Check 3] Verifying Oil Conservation (Ceil(raw/2) aggregation)..."
    Grant-Synced -PlayerId 1 -Gold 6000 -Iron 200 -Oil 100
    # Remember TheTransmutator gives +40 OilProd! Record baseline OilProd before training mechanical units.
    $fsOil0 = Invoke-Control 27901 "faction_state"
    $oilProd0 = [int](($fsOil0.players | Where-Object { $_.playerId -eq 1 }).oilProd)
    Write-Host "   [Oil] Baseline P1 OilProd=$oilProd0 (with TheTransmutator)"

    # Train 1st Lucifer (rawOil=1 -> Ceil(1/2)=1 -> OilProd drops by 1)
    Invoke-Control 27901 "train_unit" @{ barracksId = $auc1.id; unitType = "ZX.Entities.Lucifer" } | Out-Null
    Wait-Until -TimeoutSec 10 -IntervalMs 200 -Description "1st Lucifer queued -> OilProd drops by 1" -Condition {
        $fs = Invoke-Control 27901 "faction_state"
        $op = [int](($fs.players | Where-Object { $_.playerId -eq 1 }).oilProd)
        return ($op -eq ($oilProd0 - 1))
    } | Out-Null
    Write-Host "   [Oil] 1 Lucifer queued (raw=1 -> Ceil(1/2)=1): OilProd=$($oilProd0 - 1) OK"

    # Queue 2nd Lucifer (rawOil=2 -> Ceil(2/2)=1 -> marginal cost = 0! OilProd STAYS oilProd0 - 1!)
    Invoke-Control 27901 "train_unit" @{ barracksId = $auc1.id; unitType = "ZX.Entities.Lucifer" } | Out-Null
    Start-Sleep -Milliseconds 600
    $fsOil2 = Invoke-Control 27901 "faction_state"
    $op2 = [int](($fsOil2.players | Where-Object { $_.playerId -eq 1 }).oilProd)
    Assert-True ($op2 -eq ($oilProd0 - 1)) "2 Lucifers queued (raw=2 -> Ceil(2/2)=1): expected OilProd=$($oilProd0 - 1), got $op2"
    Write-Host "   [Oil] 2 Lucifers queued (raw=2 -> Ceil(2/2)=1, marginal=0): OilProd=$op2 OK"

    # Queue 3rd Lucifer (rawOil=3 -> Ceil(3/2)=2 -> OilProd drops to oilProd0 - 2!)
    Invoke-Control 27901 "train_unit" @{ barracksId = $auc1.id; unitType = "ZX.Entities.Lucifer" } | Out-Null
    Wait-Until -TimeoutSec 10 -IntervalMs 200 -Description "3 Lucifers queued -> OilProd drops by 2" -Condition {
        $fs = Invoke-Control 27901 "faction_state"
        $op = [int](($fs.players | Where-Object { $_.playerId -eq 1 }).oilProd)
        return ($op -eq ($oilProd0 - 2))
    } | Out-Null
    Write-Host "   [Oil] 3 Lucifers queued (raw=3 -> Ceil(3/2)=2): OilProd=$($oilProd0 - 2) OK"

    # Queue 4th Lucifer (rawOil=4 -> Ceil(4/2)=2 -> marginal cost = 0! OilProd STAYS oilProd0 - 2!)
    Invoke-Control 27901 "train_unit" @{ barracksId = $auc1.id; unitType = "ZX.Entities.Lucifer" } | Out-Null
    Start-Sleep -Milliseconds 600
    $fsOil4 = Invoke-Control 27901 "faction_state"
    $op4 = [int](($fsOil4.players | Where-Object { $_.playerId -eq 1 }).oilProd)
    Assert-True ($op4 -eq ($oilProd0 - 2)) "4 Lucifers queued (raw=4 -> Ceil(4/2)=2): expected OilProd=$($oilProd0 - 2), got $op4"
    Write-Host "   [Oil] 4 Lucifers queued (raw=4 -> Ceil(4/2)=2, marginal=0): OilProd=$op4 OK"

    # Speed up until all 4 finish training and verify ALIVE upkeep is ALSO exactly oilProd0 - 2!
    Invoke-Control 27901 "set_game_speed" @{ speed = 15.0 } | Out-Null
    Wait-Until -TimeoutSec 90 -IntervalMs 300 -Description "4 Lucifers finish training" -Condition {
        $lu = (Invoke-Control 27901 "list_entities" @{ typeContains = "Lucifer"; onlyPlayer = $true; limit = 20 }).entities
        return (@($lu).Count -ge 4)
    } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 1.0 } | Out-Null
    $fsOilAliveH = Invoke-Control 27901 "faction_state"
    $fsOilAliveC = Invoke-Control 27902 "faction_state"
    $opAliveH = [int](($fsOilAliveH.players | Where-Object { $_.playerId -eq 1 }).oilProd)
    $opAliveC = [int](($fsOilAliveC.players | Where-Object { $_.playerId -eq 1 }).oilProd)
    Assert-True ($opAliveH -eq ($oilProd0 - 2) -and $opAliveC -eq ($oilProd0 - 2)) "Alive 4 Lucifers (raw=4 -> halved=2): expected $($oilProd0 - 2), got H=$opAliveH C=$opAliveC"

    # Trigger 8-hour step synchronously and verify oil stock drops by exactly 2 (NOT 4)!
    Pause-Synced
    $oilPre8h = [int](((Invoke-Control 27901 "faction_state").players | Where-Object { $_.playerId -eq 1 }).oil)
    Invoke-Control 27901 "coop_tech_diag" @{ testTrigger8h = $true; playerId = 1 } | Out-Null
    Invoke-Control 27902 "coop_tech_diag" @{ testTrigger8h = $true; playerId = 1 } | Out-Null
    $oilAfter8hH = [int](((Invoke-Control 27901 "faction_state").players | Where-Object { $_.playerId -eq 1 }).oil)
    $oilAfter8hC = [int](((Invoke-Control 27902 "faction_state").players | Where-Object { $_.playerId -eq 1 }).oil)
    Resume-Synced
    $oilDrop8h = $oilPre8h - $oilAfter8hH
    Write-Host ("   [Oil 8h Step] Oil before={0}, after H={1} C={2}, delta=-{3} (expected -2 for raw=4)" -f $oilPre8h, $oilAfter8hH, $oilAfter8hC, $oilDrop8h)
    Assert-True ($oilDrop8h -eq 2 -and $oilAfter8hH -eq $oilAfter8hC) "8h oil deduction must be exactly 2, got $oilDrop8h (H=$oilAfter8hH C=$oilAfter8hC)"
    Write-Host "   [PASS] Oil Conservation queued + alive + 8h deduction all exact!"

    # 4. Verify ShockingTower Debuff (normal zombie yes, Boss no before Spire, Boss yes after Spire & permanent after Spire destroyed!)
    Write-Host "   [Check 4] Verifying Electromagnetic Suppression & Wonder Permanence (Academy + Spire)..."
    $normZ = (Invoke-Control 27901 "list_entities" @{ typeContains = "ZombieWorker"; limit = 10 }).entities | Select-Object -First 1
    if ($null -eq $normZ) { $normZ = (Invoke-Control 27901 "list_entities" @{ typeContains = "ZombieWeak"; limit = 10 }).entities | Select-Object -First 1 }
    $bossZ = (Invoke-Control 27901 "list_entities" @{ typeContains = "ZombieGiant"; limit = 10 }).entities | Select-Object -First 1
    if ($null -eq $bossZ) { $bossZ = (Invoke-Control 27901 "list_entities" @{ typeContains = "ZombieMutant"; limit = 10 }).entities | Select-Object -First 1 }
    Assert-True ($null -ne $normZ) "Could not find a normal zombie on map"

    Pause-Synced
    $sNormH = Invoke-Control 27901 "coop_tech_diag" @{ testShockTowerId = $shock1.id; testShockTargetId = $normZ.id }
    $sNormC = Invoke-Control 27902 "coop_tech_diag" @{ testShockTowerId = $shock1.id; testShockTargetId = $normZ.id }
    Assert-True ([bool]$sNormH.shockDebuffActive -and [bool]$sNormC.shockDebuffActive) "Normal zombie must receive ShockSuppression debuff"
    if ($null -ne $bossZ) {
        $sBossPreH = Invoke-Control 27901 "coop_tech_diag" @{ testShockTowerId = $shock1.id; testShockTargetId = $bossZ.id }
        $sBossPreC = Invoke-Control 27902 "coop_tech_diag" @{ testShockTowerId = $shock1.id; testShockTargetId = $bossZ.id }
        Assert-True ((-not [bool]$sBossPreH.shockDebuffActive) -and (-not [bool]$sBossPreC.shockDebuffActive)) "Boss $($bossZ.type) MUST NOT be debuffed before TheSpire"
        Write-Host "   [Shock] Pre-Spire: normal=$($normZ.type) debuffed=True, boss=$($bossZ.type) debuffed=False OK"
    }
    Resume-Synced

    # Place TheAcademy & TheSpire -> verify permanent milestones trigger (+30% speed & Boss debuff)
    $acad = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.TheAcademy" -SizeW 5 -SizeH 5
    $spire = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $cc1.id -Cx ([int]$cc1.x) -Cy ([int]$cc1.y) -BuildingType "ZX.Entities.TheSpire" -SizeW 5 -SizeH 5
    Wait-Until -TimeoutSec 15 -IntervalMs 200 -Description "AcademyEverCompleted & SpireEverCompleted true on Host & Client" -Condition {
        $dH = Invoke-Control 27901 "coop_tech_diag"
        $dC = Invoke-Control 27902 "coop_tech_diag"
        return ($dH.academyEverCompleted -and $dC.academyEverCompleted -and $dH.spireEverCompleted -and $dC.spireEverCompleted)
    } | Out-Null

    $spd30H = Invoke-Control 27901 "coop_tech_diag" @{ probeUnitId = $ranger1.id }
    Write-Host ("   [Speed +30% Academy] P1 Ranger speed={0:F4} (expected {1:F4})" -f $spd30H.unitComputedSpeed, ($baseSpd * 1.30))
    Assert-Near ([double]$spd30H.unitComputedSpeed) ($baseSpd * 1.30) 0.02 "P1 Ranger speed should upgrade to +30% after TheAcademy"

    # 5. Destroy researching buildings AND both Wonders -> verify ALL 4 techs + Academy/Spire upgrades are 100% PERMANENT!
    Write-Host "   [Check 5] Destroying researching buildings & Wonders to prove permanent retention..."
    Pause-Synced
    foreach ($killId in @($sc1.id, $sc2.id, $foundry1.id, $auc1.id, $trans1.id, $acad.id, $spire.id)) {
        Invoke-Control 27901 "lobby_action" @{ action = "test_kill_entity"; entityId = $killId } | Out-Null
        Invoke-Control 27902 "lobby_action" @{ action = "test_kill_entity"; entityId = $killId } | Out-Null
    }
    Resume-Synced
    Start-Sleep -Milliseconds 800

    $dPermH = Invoke-Control 27901 "coop_tech_diag" @{ probeUnitId = $ranger1.id }
    $dPermC = Invoke-Control 27902 "coop_tech_diag" @{ probeUnitId = $ranger1.id }
    Assert-True ($dPermH.p1GridMobility -and $dPermH.p1ShockSuppression -and $dPermH.p1MechOilEfficiency -and $dPermH.p1AcidResistantCoating) "Host P1 lost custom tech after building destruction!"
    Assert-True ($dPermC.p1GridMobility -and $dPermC.p1ShockSuppression -and $dPermC.p1MechOilEfficiency -and $dPermC.p1AcidResistantCoating) "Client P1 lost custom tech after building destruction!"
    Assert-True ($dPermH.academyEverCompleted -and $dPermH.spireEverCompleted -and $dPermC.academyEverCompleted -and $dPermC.spireEverCompleted) "Academy/Spire permanent milestones reverted after destruction!"
    Assert-Near ([double]$dPermH.unitComputedSpeed) ($baseSpd * 1.30) 0.02 "GridMobility +30% must remain permanent after TheAcademy & SoldiersCenter destroyed"
    if ($null -ne $bossZ) {
        Pause-Synced
        $sBossPostH = Invoke-Control 27901 "coop_tech_diag" @{ testShockTowerId = $shock1.id; testShockTargetId = $bossZ.id }
        $sBossPostC = Invoke-Control 27902 "coop_tech_diag" @{ testShockTowerId = $shock1.id; testShockTargetId = $bossZ.id }
        Resume-Synced
        Assert-True ([bool]$sBossPostH.shockDebuffActive -and [bool]$sBossPostC.shockDebuffActive) "Boss $($bossZ.type) MUST be debuffed permanently even after TheSpire is destroyed"
        Write-Host "   [PASS] Post-Spire destruction: Boss $($bossZ.type) debuffed=True permanently!"
    }
    Write-Host "   [PASS] All 4 techs + Academy(+30%) + Spire(Boss) retained permanently after destruction!"

    # 6. Trigger mid-game snapshot resync -> verify full ScriptVariables persistence & lockstep continuity!
    Write-Host "   [Check 6] Triggering snapshot resync & verifying persistence + lockstep checksum match..."
    $hashBefore = (Invoke-Control 27901 "coop_tech_diag").hash
    $hashBeforeC = (Invoke-Control 27902 "coop_tech_diag").hash
    Assert-True ($hashBefore -eq $hashBeforeC) "CoopTech hash mismatch before resync: H=$hashBefore C=$hashBeforeC"
    Invoke-Control 27901 "lobby_action" @{ action = "request_resync" } | Out-Null
    Start-Sleep -Milliseconds 1500
    Wait-Until -TimeoutSec 60 -IntervalMs 400 -Description "Both peers complete resync reload and resume" -Condition {
        $lh = Try-Control 27901 "lobby_state"
        $lc = Try-Control 27902 "lobby_state"
        if (-not ($lh -and $lc -and $lh.inLevel -and -not $lh.loading -and $lc.inLevel -and -not $lc.loading)) { return $false }
        $h = Try-Control 27901 "game_state"
        $c = Try-Control 27902 "game_state"
        return ($h -and $c -and (-not $h.paused) -and (-not $c.paused))
    } | Out-Null

    $dResH = Invoke-Control 27901 "coop_tech_diag" @{ probeUnitId = $ranger1.id }
    $dResC = Invoke-Control 27902 "coop_tech_diag" @{ probeUnitId = $ranger1.id }
    Assert-True ($dResH.p1GridMobility -and $dResH.p1ShockSuppression -and $dResH.p1MechOilEfficiency -and $dResH.p1AcidResistantCoating) "Host lost tech after resync!"
    Assert-True ($dResC.p1GridMobility -and $dResC.p1ShockSuppression -and $dResC.p1MechOilEfficiency -and $dResC.p1AcidResistantCoating) "Client lost tech after resync!"
    Assert-True ($dResH.academyEverCompleted -and $dResH.spireEverCompleted -and $dResC.academyEverCompleted -and $dResC.spireEverCompleted) "Permanent Wonder flags lost after resync!"
    Assert-True ([bool]$dResH.unitInDetEnergyGrid -and [bool]$dResC.unitInDetEnergyGrid) "Deterministic energy grid mirror not restored after resync!"
    Assert-Near ([double]$dResH.unitComputedSpeed) ($baseSpd * 1.30) 0.02 "GridMobility +30% not preserved after resync"
    Assert-True ($dResH.hash -eq $dResC.hash) "CoopTech hash diverged after resync: H=$($dResH.hash) C=$($dResC.hash)"
    Write-Host "   [PASS] Snapshot resync preserved 100% of CoopTech state, Wonder flags, energy mirror & hash ($($dResH.hash))!"

    # Advance 180 ticks to verify sustained StateChecksum MATCH
    $t0 = [int](Invoke-Control 27901 "game_state").tick
    Invoke-Control 27901 "set_game_speed" @{ speed = 6.0 } | Out-Null
    Wait-Until -TimeoutSec 30 -IntervalMs 300 -Description "Advance 180 ticks post-resync" -Condition {
        $h = Invoke-Control 27901 "game_state"
        $c = Invoke-Control 27902 "game_state"
        return ($h.tick -ge ($t0 + 180) -and $c.tick -ge ($t0 + 180))
    } | Out-Null
    Stop-AllGames

    # Audit Host & Client logs for Suite A
    $logH = Join-Path $GameDir "TABCoopMod.tech_host.log"
    $logC = Join-Path $GameDir "TABCoopMod.tech_client.log"
    $errH = @(Select-String -Path $logH -Pattern "\[ERROR\]" -ErrorAction SilentlyContinue)
    $errC = @(Select-String -Path $logC -Pattern "\[ERROR\]" -ErrorAction SilentlyContinue)
    $misH = @(Select-String -Path $logH -Pattern "\[StateChecksum\].*MISMATCH" -ErrorAction SilentlyContinue)
    $misC = @(Select-String -Path $logC -Pattern "\[StateChecksum\].*MISMATCH" -ErrorAction SilentlyContinue)
    $matH = @(Select-String -Path $logH -Pattern "\[StateChecksum\] Tick \d+ MATCH" -ErrorAction SilentlyContinue)
    Write-Host ("   [Log Audit Suite A] MATCH={0}, MISMATCH H={1}/C={2}, ERROR H={3}/C={4}" -f $matH.Count, $misH.Count, $misC.Count, $errH.Count, $errC.Count)
    Assert-True ($errH.Count -eq 0 -and $errC.Count -eq 0) "Suite A had [ERROR] lines in logs!"
    Assert-True ($misH.Count -eq 0 -and $misC.Count -eq 0) "Suite A had StateChecksum MISMATCH!"
    Assert-True ($matH.Count -ge 2) "Suite A expected >=2 StateChecksum MATCH lines!"
    Write-Host "   === SUITE A PASSED 100%! ==="

    # =========================================================================
    # SUITE B: Scope Gate & Archon BalancedPlus Verification
    # =========================================================================
    Write-Host "`n=== SUITE B: Scope Gate & Archon BalancedPlus Verification ==="
    $hostProc = Start-TabInstance -Role "tech_archon_host" -Port 27901
    Start-Sleep -Milliseconds 1500
    $clientProc = Start-TabInstance -Role "tech_archon_client" -Port 27902

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Suite B mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    # 1. Start Archon BalancedPlus (default lobby mode is Archon, default preset is Balanced -> toggle once -> BalancedPlus!)
    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    # Cycle balance preset until BalancedPlus
    for ($i = 0; $i -lt 4; $i++) {
        $ls = Invoke-Control 27901 "lobby_state"
        if ($ls.balancePreset -eq "BalancedPlus") { break }
        Invoke-Control 27901 "lobby_action" @{ action = "toggle_balance_preset" } | Out-Null
        Start-Sleep -Milliseconds 100
    }
    $lsB = Invoke-Control 27901 "lobby_state"
    Assert-True ($lsB.coopGameMode -eq "Archon" -and $lsB.balancePreset -eq "BalancedPlus") "Expected Archon + BalancedPlus, got $($lsB.coopGameMode)/$($lsB.balancePreset)"

    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null
    Wait-Until -TimeoutSec 15 -Description "Client joined Archon BalancedPlus" -Condition {
        $c = Invoke-Control 27902 "lobby_state"
        return ($c.peers.Count -eq 2 -and $c.balancePreset -eq "BalancedPlus")
    } | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart Archon" -Condition { (Invoke-Control 27901 "lobby_state").canStart } | Out-Null

    Invoke-Control 27901 "lobby_action" @{ action = "open_new_survival" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Archon save name InputBox open" -Condition {
        $s = Invoke-Control 27901 "lobby_state"
        return ($s.anyModalOpen -and -not $s.lobbyWindowOpen -and $s.modalHasEditBox)
    } | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "confirm_modal"; inputText = "tabcoop_tech_verify_archon" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Archon config open" -Condition {
        $s = Try-Control 27901 "lobby_state"
        return ($s -and $s.anyModalOpen -and -not $s.lobbyWindowOpen -and -not $s.modalHasEditBox)
    } | Out-Null
    Start-Sleep -Milliseconds 150
    Invoke-Control 27901 "lobby_action" @{ action = "confirm_modal" } | Out-Null

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both in synced Archon BalancedPlus level" -Condition {
        $lh = Try-Control 27901 "lobby_state"
        $lc = Try-Control 27902 "lobby_state"
        if ($lh -and -not $lh.inLevel) { Try-Control 27901 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        if ($lc -and -not $lc.inLevel) { Try-Control 27902 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        if (-not ($lh -and $lc -and $lh.inLevel -and -not $lh.loading -and $lc.inLevel -and -not $lc.loading)) { return $false }
        $h = Try-Control 27901 "game_state"
        $c = Try-Control 27902 "game_state"
        return ($h -and $c -and (-not $h.paused) -and (-not $c.paused) -and $h.tick -ge 5 -and $c.tick -ge 5)
    } | Out-Null

    Invoke-Control 27901 "set_cc_invuln" @{ enabled = $true } | Out-Null
    Invoke-Control 27902 "set_cc_invuln" @{ enabled = $true } | Out-Null

    $dArchH = Invoke-Control 27901 "coop_tech_diag"
    $dArchC = Invoke-Control 27902 "coop_tech_diag"
    Assert-True ($dArchH.featureEnabled -and $dArchC.featureEnabled -and (-not $dArchH.isMultiFaction) -and $dArchH.balancePreset -eq "BalancedPlus") "Archon BalancedPlus must enable CoopTech on Host & Client"
    Write-Host "   [PASS] Archon BalancedPlus: IsFeatureEnabled=True on Host & Client!"

    # Test Archon Oil Conservation + 8h step!
    $ccA = (Invoke-Control 27901 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true; limit = 5 }).entities | Select-Object -First 1
    Grant-Synced -PlayerId 1 -Gold 15000 -Wood 500 -Stone 500 -Iron 500 -Oil 100 -ExtraStorage 1000 -ExtraWorkers 1500 -ExtraEnergy 1500 -ExtraFood 1500
    $aucA = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $ccA.id -Cx ([int]$ccA.x) -Cy ([int]$ccA.y) -BuildingType "ZX.Entities.AdvancedUnitCenter" -SizeW 3 -SizeH 3
    $transA = ForcePlace-NearCc -Port 27901 -PlayerId 1 -BuilderId $ccA.id -Cx ([int]$ccA.x) -Cy ([int]$ccA.y) -BuildingType "ZX.Entities.TheTransmutator" -SizeW 5 -SizeH 5
    Research-CustomTech -BuildingId $aucA.id -CmdId $CMD_MECH_OIL -DiagFlag "p1MechOilEfficiency" -Label "Archon Oil Conservation"

    Grant-Synced -PlayerId 1 -Gold 5000 -Iron 200 -Oil 100
    $oilProdA0 = [int](Invoke-Control 27901 "coop_tech_diag").oilProd
    Invoke-Control 27901 "train_unit" @{ barracksId = $aucA.id; unitType = "ZX.Entities.Lucifer" } | Out-Null
    Invoke-Control 27901 "train_unit" @{ barracksId = $aucA.id; unitType = "ZX.Entities.Lucifer" } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 15.0 } | Out-Null
    Wait-Until -TimeoutSec 75 -IntervalMs 300 -Description "2 Lucifers finish training in Archon BalancedPlus" -Condition {
        $lu = (Invoke-Control 27901 "list_entities" @{ typeContains = "Lucifer"; onlyPlayer = $true; limit = 20 }).entities
        return (@($lu).Count -ge 2)
    } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 1.0 } | Out-Null
    $dArchOilH = Invoke-Control 27901 "coop_tech_diag"
    $dArchOilC = Invoke-Control 27902 "coop_tech_diag"
    Assert-True ([int]$dArchOilH.oilProd -eq ($oilProdA0 - 1) -and [int]$dArchOilC.oilProd -eq ($oilProdA0 - 1)) "Archon BalancedPlus 2 Lucifers (raw=2 -> halved=1): expected $($oilProdA0 - 1), got H=$($dArchOilH.oilProd) C=$($dArchOilC.oilProd)"
    Pause-Synced
    $archOilPre = [int](Invoke-Control 27901 "game_state").oil
    $arch8hH = Invoke-Control 27901 "coop_tech_diag" @{ testTrigger8h = $true; playerId = 1 }
    $arch8hC = Invoke-Control 27902 "coop_tech_diag" @{ testTrigger8h = $true; playerId = 1 }
    Resume-Synced
    $archOilDrop = $archOilPre - [int]$arch8hH.oilAfter8h
    Write-Host ("   [Archon Oil 8h] before={0}, after H={1} C={2}, delta=-{3} (expected -1)" -f $archOilPre, $arch8hH.oilAfter8h, $arch8hC.oilAfter8h, $archOilDrop)
    Assert-True ($archOilDrop -eq 1 -and [int]$arch8hH.oilAfter8h -eq [int]$arch8hC.oilAfter8h) "Archon 8h oil deduction must be exactly 1, got $archOilDrop"
    Write-Host "   [PASS] Archon BalancedPlus Oil Conservation exact (2 Lucifers => -1 OilProd, -1 per 8h) on Host & Client!"

    # Verify Archon non-Mod map isolation: load vanilla 1_Backup.zxsav via single-instance check after stopping
    Stop-AllGames
    $logAH = Join-Path $GameDir "TABCoopMod.tech_archon_host.log"
    $logAC = Join-Path $GameDir "TABCoopMod.tech_archon_client.log"
    $errAH = @(Select-String -Path $logAH -Pattern "\[ERROR\]" -ErrorAction SilentlyContinue)
    $errAC = @(Select-String -Path $logAC -Pattern "\[ERROR\]" -ErrorAction SilentlyContinue)
    $misAH = @(Select-String -Path $logAH -Pattern "\[StateChecksum\].*MISMATCH" -ErrorAction SilentlyContinue)
    $misAC = @(Select-String -Path $logAC -Pattern "\[StateChecksum\].*MISMATCH" -ErrorAction SilentlyContinue)
    $matAH = @(Select-String -Path $logAH -Pattern "\[StateChecksum\] Tick \d+ MATCH" -ErrorAction SilentlyContinue)
    Write-Host ("   [Log Audit Suite B] MATCH={0}, MISMATCH H={1}/C={2}, ERROR H={3}/C={4}" -f $matAH.Count, $misAH.Count, $misAC.Count, $errAH.Count, $errAC.Count)
    Assert-True ($errAH.Count -eq 0 -and $errAC.Count -eq 0) "Suite B had [ERROR] lines!"
    Assert-True ($misAH.Count -eq 0 -and $misAC.Count -eq 0) "Suite B had StateChecksum MISMATCH!"
    Assert-True ($matAH.Count -ge 1) "Suite B expected >=1 StateChecksum MATCH line!"

    # Quick non-Mod map scope gate check on 1_Backup.zxsav
    Write-Host "   [Check Scope Gate Negative] Loading non-Mod save 1_Backup.zxsav..."
    $soloProc = Start-TabInstance -Role "tech_solo_nonmod" -Port 27901 -AutoSave (Join-Path $savesDir "1_Backup.zxsav")
    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 400 -Description "Non-Mod 1_Backup.zxsav loaded" -Condition {
        $l = Try-Control 27901 "lobby_state"
        return ($l -and $l.inLevel -and -not $l.loading)
    } | Out-Null
    $dNonMod = Invoke-Control 27901 "coop_tech_diag"
    Assert-True (-not [bool]$dNonMod.featureEnabled -and -not [bool]$dNonMod.isModCreatedLevel) "Non-Mod save MUST have featureEnabled=False!"
    $scNonMod = (Invoke-Control 27901 "list_entities" @{ typeContains = "SoldiersCenter"; onlyPlayer = $true; limit = 10 }).entities | Select-Object -First 1
    if ($null -ne $scNonMod) {
        $dSc = Invoke-Control 27901 "coop_tech_diag" @{ inspectBuildingId = $scNonMod.id }
        $cGm = $dSc.buildingCommands | Where-Object { [int]$_.id -eq $CMD_GRID_MOBILITY } | Select-Object -First 1
        Assert-True ($null -eq $cGm -or (-not [bool]$cGm.visible)) "GridMobility MUST be hidden on non-Mod map!"
    }
    Write-Host "   [PASS] Non-Mod save 1_Backup.zxsav strictly inert (featureEnabled=False, buttons hidden)!"
    Write-Host "`nALL COOP TECH TREE VERIFICATION SUITES PASSED!"
}
finally {
    Stop-AllGames
    Get-ChildItem -Path $savesDir -Filter "tabcoop_tech_verify*" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
}
