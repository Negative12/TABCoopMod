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
foreach ($sub in @("camp_skip_host", "camp_skip_client")) {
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
    $psi.EnvironmentVariables.Remove("TABCOOP_TEST")
    return [System.Diagnostics.Process]::Start($psi)
}

try {
    Write-Host "[1/8] Launching Host (27921) & Client (27922)..."
    $hostProc = Start-TabInstance -Role "camp_skip_host" -Port 27921
    Start-Sleep -Milliseconds 1200
    $clientProc = Start-TabInstance -Role "camp_skip_client" -Port 27922

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Both mainMenuReady" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Write-Host "[2/8] Forming loopback Co-op room and readying Client..."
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

    Write-Host "[3/8] Host entering Campaign Hub with unlocked Swarm & Tactic prerequisites..."
    $enterRes = Invoke-Control 27921 "campaign_hub_action" @{
        op = "enter_test_hub"
        researchPoints = 200
        completeMissions = "prereqs_swarm_tactic"
    }
    Assert-True ($enterRes.ok) "enter_test_hub failed"

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 300 -Description "Both enter Campaign Hub & Host skip buttons appear" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        if (-not ($h -and $c -and $h.inCampaignHub -and $c.inCampaignHub -and -not $h.inLevel -and -not $c.inLevel)) { return $false }
        $ov = Try-Control 27921 "campaign_hub_action" @{ op = "skip_overlay_state" }
        return ($ov -and $ov.buttons.Count -ge 2)
    } | Out-Null
    Start-Sleep -Milliseconds 500

    $hostOv = Invoke-Control 27921 "campaign_hub_action" @{ op = "skip_overlay_state" }
    $clientOv = Invoke-Control 27922 "campaign_hub_action" @{ op = "skip_overlay_state" }
    $swarmBtns = @($hostOv.buttons | Where-Object { $_.missionType -eq "Swarm" -and $_.visible -and $_.enabled })
    $tacticBtns = @($hostOv.buttons | Where-Object { $_.missionType -eq "Tactic" -and $_.visible -and $_.enabled })
    $colonyBtns = @($hostOv.buttons | Where-Object { $_.missionType -eq "Colony" })

    Write-Host ("      Host Skip Buttons: total=$($hostOv.buttons.Count), swarm=$($swarmBtns.Count), tactic=$($tacticBtns.Count), colony=$($colonyBtns.Count); Client buttons=$($clientOv.buttons.Count)")
    Assert-True ($swarmBtns.Count -ge 1) "Expected at least 1 visible Skip button beside an unlocked Swarm mission"
    Assert-True ($tacticBtns.Count -ge 1) "Expected at least 1 visible Skip button beside an unlocked Tactic (Hero) mission"
    Assert-True ($colonyBtns.Count -eq 0) "Colony missions must NEVER show Skip buttons"
    Assert-True ($clientOv.buttons.Count -eq 0) "Read-only Client must have 0 Skip buttons"

    Invoke-Control 27921 "screenshot" @{ tag = "01_hub_host_skip_buttons" } | Out-Null
    Invoke-Control 27922 "screenshot" @{ tag = "01_hub_client_no_skip_buttons" } | Out-Null

    Write-Host "[4/8] Clicking real Skip button on Swarm mission & confirming modal..."
    $targetSwarm = $swarmBtns | Select-Object -First 1
    $swarmId = $targetSwarm.missionId
    $hostBefore = Invoke-Control 27921 "lobby_state"
    $missionsBefore = (Invoke-Control 27921 "list_missions").missions
    $unlockedCountBefore = @($missionsBefore | Where-Object { $_.playable }).Count

    $clickSwarm = Invoke-Control 27921 "campaign_hub_action" @{ op = "click_skip_button"; missionId = $swarmId }
    Assert-True ($clickSwarm.ok) "click_skip_button($swarmId) returned false"
    Wait-Until -TimeoutSec 8 -Description "Yes/No confirmation modal opens for Swarm skip" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        return $h.anyModalOpen
    } | Out-Null
    Start-Sleep -Milliseconds 250
    Invoke-Control 27921 "screenshot" @{ tag = "02_host_swarm_skip_confirm_modal" } | Out-Null

    $confSwarm = Invoke-Control 27921 "lobby_action" @{ action = "confirm_modal" }
    Assert-True ($confSwarm.ok) "confirm_modal failed on Swarm skip confirmation"

    Wait-Until -TimeoutSec 12 -IntervalMs 250 -Description "Swarm skip completes and syncs to Client" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        $c = Invoke-Control 27922 "lobby_state"
        $hm = (Invoke-Control 27921 "list_missions").missions | Where-Object { $_.id -eq $swarmId } | Select-Object -First 1
        $cm = (Invoke-Control 27922 "list_missions").missions | Where-Object { $_.id -eq $swarmId } | Select-Object -First 1
        return (-not $h.anyModalOpen -and $hm -and $cm -and $hm.completed -and $cm.completed -and
                $c.campaignHubConfig.empirePoints -eq $h.campaignHubConfig.empirePoints -and
                $c.campaignHubConfig.researchPoints -eq $h.campaignHubConfig.researchPoints)
    } | Out-Null

    # Wait briefly if WorldMap unveil animation is still playing so skip overlay refreshes cleanly
    Wait-Until -TimeoutSec 10 -IntervalMs 250 -Description "WorldMap settles after Swarm skip" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        $ov = Invoke-Control 27921 "campaign_hub_action" @{ op = "skip_overlay_state" }
        $tBtns = @($ov.buttons | Where-Object { $_.missionType -eq "Tactic" -and $_.visible })
        return ($tBtns.Count -ge 1)
    } | Out-Null

    $hostAfterSwarm = Invoke-Control 27921 "lobby_state"
    $missionsAfterSwarm = (Invoke-Control 27921 "list_missions").missions
    $swarmMetaAfter = $missionsAfterSwarm | Where-Object { $_.id -eq $swarmId } | Select-Object -First 1
    $ovAfterSwarm = Invoke-Control 27921 "campaign_hub_action" @{ op = "skip_overlay_state" }
    $stillHasSwarmBtn = @($ovAfterSwarm.buttons | Where-Object { $_.missionId -eq $swarmId }).Count -gt 0

    Assert-True ($swarmMetaAfter.completed -and -not $swarmMetaAfter.playable -and -not $swarmMetaAfter.skippable) "Swarm mission $swarmId must be marked completed and no longer skippable"
    Assert-True (-not $stillHasSwarmBtn) "Skipped Swarm button must be removed from overlay"
    Assert-True ($hostAfterSwarm.campaignHubConfig.empirePoints -eq ($hostBefore.campaignHubConfig.empirePoints + $targetSwarm.empireReward)) "EmpirePoints mismatch after Swarm skip"
    Assert-True ($hostAfterSwarm.campaignHubConfig.researchPoints -eq ($hostBefore.campaignHubConfig.researchPoints + $targetSwarm.researchReward)) "ResearchPoints mismatch after Swarm skip"
    Assert-True ($hostAfterSwarm.campaignHubConfig.lastMissionId -eq $swarmId) "lastMissionId should update to $swarmId"
    Write-Host "      Swarm '$swarmId' skipped cleanly: +$($targetSwarm.empireReward) EP, +$($targetSwarm.researchReward) RP; Client synced!"

    Invoke-Control 27921 "screenshot" @{ tag = "03_host_after_swarm_skip" } | Out-Null
    Invoke-Control 27922 "screenshot" @{ tag = "03_client_after_swarm_skip" } | Out-Null

    Write-Host "[5/8] Clicking real Skip button on Tactic (Hero) mission & confirming modal..."
    $targetTactic = $ovAfterSwarm.buttons | Where-Object { $_.missionType -eq "Tactic" -and $_.visible -and $_.enabled } | Select-Object -First 1
    Assert-True ($null -ne $targetTactic) "Expected visible Tactic skip button before Tactic skip test"
    $tacticId = $targetTactic.missionId
    $hostBeforeTactic = Invoke-Control 27921 "lobby_state"

    $clickTactic = Invoke-Control 27921 "campaign_hub_action" @{ op = "click_skip_button"; missionId = $tacticId }
    Assert-True ($clickTactic.ok) "click_skip_button($tacticId) returned false"
    Wait-Until -TimeoutSec 8 -Description "Yes/No confirmation modal opens for Tactic skip" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        return $h.anyModalOpen
    } | Out-Null
    Start-Sleep -Milliseconds 250
    Invoke-Control 27921 "screenshot" @{ tag = "04_host_tactic_skip_confirm_modal" } | Out-Null

    $confTactic = Invoke-Control 27921 "lobby_action" @{ action = "confirm_modal" }
    Assert-True ($confTactic.ok) "confirm_modal failed on Tactic skip confirmation"

    Wait-Until -TimeoutSec 12 -IntervalMs 250 -Description "Tactic skip completes and syncs rewards/perks to Client" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        $c = Invoke-Control 27922 "lobby_state"
        $hm = (Invoke-Control 27921 "list_missions").missions | Where-Object { $_.id -eq $tacticId } | Select-Object -First 1
        $cm = (Invoke-Control 27922 "list_missions").missions | Where-Object { $_.id -eq $tacticId } | Select-Object -First 1
        return (-not $h.anyModalOpen -and $hm -and $cm -and $hm.completed -and $cm.completed -and
                $c.campaignHubConfig.empirePoints -eq $h.campaignHubConfig.empirePoints -and
                $c.campaignHubConfig.researchPoints -eq $h.campaignHubConfig.researchPoints -and
                $c.campaignHubConfig.heroPerksAvailable -eq $h.campaignHubConfig.heroPerksAvailable)
    } | Out-Null
    Start-Sleep -Milliseconds 400

    $hostAfterTactic = Invoke-Control 27921 "lobby_state"
    $missionsAfterTactic = (Invoke-Control 27921 "list_missions").missions
    $tacticMetaAfter = $missionsAfterTactic | Where-Object { $_.id -eq $tacticId } | Select-Object -First 1
    $ovAfterTactic = Invoke-Control 27921 "campaign_hub_action" @{ op = "skip_overlay_state" }
    $stillHasTacticBtn = @($ovAfterTactic.buttons | Where-Object { $_.missionId -eq $tacticId }).Count -gt 0

    Assert-True ($tacticMetaAfter.completed -and -not $tacticMetaAfter.playable -and -not $tacticMetaAfter.skippable) "Tactic mission $tacticId must be marked completed and no longer skippable"
    Assert-True (-not $stillHasTacticBtn) "Skipped Tactic button must be removed from overlay"
    Assert-True ($hostAfterTactic.campaignHubConfig.empirePoints -eq ($hostBeforeTactic.campaignHubConfig.empirePoints + $targetTactic.empireReward)) "EmpirePoints mismatch after Tactic skip"
    Assert-True ($hostAfterTactic.campaignHubConfig.researchPoints -eq ($hostBeforeTactic.campaignHubConfig.researchPoints + $targetTactic.researchReward)) "ResearchPoints mismatch after Tactic skip"
    Assert-True ($hostAfterTactic.campaignHubConfig.heroPerksAvailable -eq ($hostBeforeTactic.campaignHubConfig.heroPerksAvailable + $targetTactic.heroPerksReward)) "HeroPerks mismatch after Tactic skip"
    Write-Host "      Tactic '$tacticId' skipped cleanly: +$($targetTactic.empireReward) EP, +$($targetTactic.researchReward) RP, +$($targetTactic.heroPerksReward) Perks; Client synced!"

    Invoke-Control 27921 "screenshot" @{ tag = "05_host_after_tactic_skip" } | Out-Null
    Invoke-Control 27922 "screenshot" @{ tag = "05_client_after_tactic_skip" } | Out-Null

    Write-Host "[6/8] Verifying section switch hides Skip buttons cleanly..."
    Invoke-Control 27921 "campaign_hub_action" @{ op = "set_section"; section = 1 } | Out-Null
    Wait-Until -TimeoutSec 8 -Description "Section switches to Research (1) and overlay clears" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        $ov = Invoke-Control 27921 "campaign_hub_action" @{ op = "skip_overlay_state" }
        return ($h.campaignHubSection -eq 1 -and $ov.buttons.Count -eq 0)
    } | Out-Null
    Invoke-Control 27921 "campaign_hub_action" @{ op = "set_section"; section = 0 } | Out-Null
    Wait-Until -TimeoutSec 8 -Description "Section returns to Missions (0)" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        $c = Invoke-Control 27922 "lobby_state"
        return ($h.campaignHubSection -eq 0 -and $c.campaignHubSection -eq 0)
    } | Out-Null

    Write-Host "[7/8] Returning to Main Menu -> verifying clean overlay teardown & intact lobby..."
    Invoke-Control 27921 "campaign_hub_action" @{ op = "return_to_main_menu" } | Out-Null
    Wait-Until -TimeoutSec 25 -IntervalMs 350 -Description "Both return to Main Menu Coop Lobby" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.onMainMenu -and $c.onMainMenu -and $h.lobbyWindowOpen -and $c.lobbyWindowOpen -and $h.sessionActive -and $c.sessionActive)
    } | Out-Null
    $ovMenu = Invoke-Control 27921 "campaign_hub_action" @{ op = "skip_overlay_state" }
    Assert-True ($ovMenu.buttons.Count -eq 0) "Skip overlay must be empty after leaving Campaign Hub"

    Write-Host "[8/8] Auditing logs & temp snapshot cleanup..."
    $saves = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Saves"
    Start-Sleep -Milliseconds 300
    $leakedTemp = Get-ChildItem $saves -Filter "__tabcoop_tmp_*" -ErrorAction SilentlyContinue
    Assert-True ($null -eq $leakedTemp -or $leakedTemp.Count -eq 0) "Saves folder must have zero leftover __tabcoop_tmp_* files"

    foreach ($role in @("camp_skip_host", "camp_skip_client")) {
        $logPath = Join-Path $GameDir "TABCoopMod.$role.log"
        Assert-True (Test-Path $logPath) "Missing log file $logPath"
        $errs = Select-String -Path $logPath -Pattern "\[ERROR\]" -ErrorAction SilentlyContinue
        Assert-True ($null -eq $errs -or $errs.Count -eq 0) "Found [ERROR] in $logPath"
        $miss = Select-String -Path $logPath -Pattern "GameBridge initialized:.*missing=(\d+)" -AllMatches
        if ($miss) {
            Write-Host ("      $role bindings: " + ($miss.Matches[0].Value))
        }
    }

    Write-Host "ALL CAMPAIGN SKIP CO-OP ASSERTIONS PASSED!"
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 400
}
