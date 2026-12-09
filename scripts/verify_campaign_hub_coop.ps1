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
    $savesDirForCollisionCheck = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Saves"
$preExistingHostSnap = Join-Path $savesDirForCollisionCheck "coop_host_snapshot.zxsav"
$preExistingHostSnapTime = if (Test-Path $preExistingHostSnap) { (Get-Item $preExistingHostSnap).LastWriteTimeUtc } else { $null }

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
    $savesDirForCollisionCheck = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Saves"
$preExistingHostSnap = Join-Path $savesDirForCollisionCheck "coop_host_snapshot.zxsav"
$preExistingHostSnapTime = if (Test-Path $preExistingHostSnap) { (Get-Item $preExistingHostSnap).LastWriteTimeUtc } else { $null }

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
foreach ($sub in @("camp_host", "camp_client")) {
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

$savesDirForCollisionCheck = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Saves"
$preExistingHostSnap = Join-Path $savesDirForCollisionCheck "coop_host_snapshot.zxsav"
$preExistingHostSnapTime = if (Test-Path $preExistingHostSnap) { (Get-Item $preExistingHostSnap).LastWriteTimeUtc } else { $null }

try {
    Write-Host "[1/9] Launching Host (27921) & Client (27922)..."
    $hostProc = Start-TabInstance -Role "camp_host" -Port 27921
    $clientProc = Start-TabInstance -Role "camp_client" -Port 27922

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Both mainMenuReady" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Write-Host "[2/9] Forming loopback Co-op room and readying Client..."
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

    Write-Host "[3/9] Verifying Lobby New Campaign modal button..."
    Invoke-Control 27921 "screenshot" @{ tag = "00_lobby_host" } | Out-Null
    Invoke-Control 27921 "lobby_action" @{ action = "open_new_campaign" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "New Campaign modal opens & lobby closes" -Condition {
        $s = Invoke-Control 27921 "lobby_state"
        return ($s.anyModalOpen -and $s.modalHasEditBox -and -not $s.lobbyWindowOpen)
    } | Out-Null
    Invoke-Control 27921 "lobby_action" @{ action = "close_top_modal" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Cancelling New Campaign reopens lobby cleanly" -Condition {
        $s = Invoke-Control 27921 "lobby_state"
        return ($s.lobbyWindowOpen -and $s.roomPhase -eq "InLobby")
    } | Out-Null

    Write-Host "[4/9] Host entering Campaign Hub -> verifying BOTH enter Campaign Hub..."
    $enterRes = Invoke-Control 27921 "campaign_hub_action" @{ op = "enter_test_hub"; researchPoints = 200 }
    Assert-True ($enterRes.ok) "enter_test_hub failed"

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 300 -Description "Host and Client enter Campaign Hub" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.inCampaignHub -and $c.inCampaignHub -and -not $h.inLevel -and -not $c.inLevel)
    } | Out-Null
    Start-Sleep -Milliseconds 600
    Invoke-Control 27921 "screenshot" @{ tag = "01_hub_host_missions" } | Out-Null
    Invoke-Control 27922 "screenshot" @{ tag = "01_hub_client_missions" } | Out-Null

    Write-Host "[5/9] Host switching sections (Research -> Hero -> Research) & configuring tech/difficulty..."
    Invoke-Control 27921 "campaign_hub_action" @{ op = "set_section"; section = 1 } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Client mirrors Research section (1)" -Condition {
        $c = Invoke-Control 27922 "lobby_state"
        return ($c.campaignHubSection -eq 1)
    } | Out-Null

    # Attempt blocked Client section switch & tech buy -> must stay read-only!
    Invoke-Control 27922 "campaign_hub_action" @{ op = "set_section"; section = 0 } | Out-Null
    Invoke-Control 27922 "campaign_hub_action" @{ op = "buy_research"; researchId = "auto" } | Out-Null
    Start-Sleep -Milliseconds 350
    $cAfterBlocked = Invoke-Control 27922 "lobby_state"
    Assert-True ($cAfterBlocked.campaignHubSection -eq 1) "Client section switch must be blocked by read-only guard"
    Assert-True ($cAfterBlocked.campaignHubConfig.researchPoints -eq 200) "Client direct tech purchase must be blocked"

    $hostRpBefore = (Invoke-Control 27921 "lobby_state").campaignHubConfig.researchPoints
    $buyRes = Invoke-Control 27921 "campaign_hub_action" @{ op = "buy_research"; researchId = "auto" }
    Assert-True ($buyRes.ok) "Host buy_research(auto) failed"
    Invoke-Control 27921 "campaign_hub_action" @{ op = "set_difficulty"; difficulty = 2 } | Out-Null

    Wait-Until -TimeoutSec 10 -Description "Client mirrors Host Research + Difficulty update" -Condition {
        $h = Invoke-Control 27921 "lobby_state"
        $c = Invoke-Control 27922 "lobby_state"
        return ($c.campaignHubConfig.researchPoints -eq $h.campaignHubConfig.researchPoints -and
                $c.campaignHubConfig.researchPoints -lt $hostRpBefore -and
                $c.campaignHubConfig.techUnlocked.Count -eq $h.campaignHubConfig.techUnlocked.Count -and
                $c.campaignHubConfig.difficulty -eq 2)
    } | Out-Null
    Invoke-Control 27921 "screenshot" @{ tag = "02_hub_host_tech" } | Out-Null
    Invoke-Control 27922 "screenshot" @{ tag = "02_hub_client_tech" } | Out-Null

    Invoke-Control 27921 "campaign_hub_action" @{ op = "set_section"; section = 2 } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Client mirrors Hero section (2)" -Condition {
        $c = Invoke-Control 27922 "lobby_state"
        return ($c.campaignHubSection -eq 2)
    } | Out-Null
    Invoke-Control 27921 "campaign_hub_action" @{ op = "set_section"; section = 0 } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Client mirrors Missions section (0)" -Condition {
        $c = Invoke-Control 27922 "lobby_state"
        return ($c.campaignHubSection -eq 0)
    } | Out-Null

    Write-Host "[6/9] Host launching Campaign Mission directly from Hub..."
    $missions = (Invoke-Control 27921 "list_missions").missions
    $firstColony = $missions | Where-Object { $_.missionType -eq "Colony" } | Select-Object -First 1
    Assert-True ($null -ne $firstColony) "No Colony mission found"
    $launchRes = Invoke-Control 27921 "campaign_hub_action" @{ op = "launch_mission"; mission = $firstColony.id }
    Assert-True ($launchRes.ok) "launch_mission failed"

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both Host and Client enter synced Campaign Mission" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.inLevel -and -not $h.inCampaignHub -and -not $h.loading -and $c.inLevel -and -not $c.inCampaignHub -and -not $c.loading)
    } | Out-Null
    $hsGame = Invoke-Control 27921 "game_state"
    $csGame = Invoke-Control 27922 "game_state"
    Assert-True ($hsGame.inCampaign -and $csGame.inCampaign) "Expected both peers inCampaign=true inside mission"
    Write-Host "      Mission started: HostTick=$($hsGame.tick), ClientTick=$($csGame.tick), UnlocksSynced=$($buyRes.config.techUnlocked.Count)"

    Write-Host "[7/9] Host exiting mission back to Campaign Hub -> verifying BOTH return to Hub..."
    $exitRes = Invoke-Control 27921 "campaign_hub_action" @{ op = "exit_level_to_hub"; save = $false }
    Assert-True ($exitRes.ok) "exit_level_to_hub failed"

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 400 -Description "Both Host and Client return from Mission back to Campaign Hub" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.inCampaignHub -and -not $h.inLevel -and $c.inCampaignHub -and -not $c.inLevel -and $h.sessionActive -and $c.sessionActive)
    } | Out-Null
    Invoke-Control 27921 "screenshot" @{ tag = "03_hub_host_returned" } | Out-Null
    Invoke-Control 27922 "screenshot" @{ tag = "03_hub_client_returned" } | Out-Null

    Write-Host "[8/9] Host returning from Campaign Hub to Main Menu -> verifying BOTH return cleanly to Co-op Lobby..."
    Invoke-Control 27921 "campaign_hub_action" @{ op = "return_to_main_menu" } | Out-Null
    Wait-Until -TimeoutSec 25 -IntervalMs 350 -Description "Both return from Campaign Hub to Main Menu Coop Lobby" -Condition {
        $h = Try-Control 27921 "lobby_state"
        $c = Try-Control 27922 "lobby_state"
        return ($h -and $c -and $h.onMainMenu -and $c.onMainMenu -and $h.lobbyWindowOpen -and $c.lobbyWindowOpen -and $h.sessionActive -and $c.sessionActive -and $h.peers.Count -eq 2 -and $c.peers.Count -eq 2)
    } | Out-Null

    Write-Host "[9/9] Inspecting dual-instance logs, immediate temp snapshot cleanup & zero save collisions..."
    $saves = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\Saves"
    Start-Sleep -Milliseconds 300
    $leakedTemp = Get-ChildItem $saves -Filter "__tabcoop_tmp_*" -ErrorAction SilentlyContinue
    Assert-True ($null -eq $leakedTemp -or $leakedTemp.Count -eq 0) "Saves folder must have zero leftover __tabcoop_tmp_* files, found: $($leakedTemp.Name -join ',')"
    $leakedCamp = Get-ChildItem $saves -Filter "coop_*campaign*" -ErrorAction SilentlyContinue
    Assert-True ($null -eq $leakedCamp -or $leakedCamp.Count -eq 0) "Saves folder must remain clean of coop_test/coop_host_campaign_hub files"
    if ($null -ne $preExistingHostSnapTime) {
        Assert-True (Test-Path $preExistingHostSnap) "Pre-existing coop_host_snapshot.zxsav must not be deleted"
        Assert-True ((Get-Item $preExistingHostSnap).LastWriteTimeUtc -eq $preExistingHostSnapTime) "Pre-existing coop_host_snapshot.zxsav must not be overwritten"
    }

    foreach ($sub in @("camp_host", "camp_client")) {
        $logPath = Join-Path $GameDir "TABCoopMod.$sub.log"
        Assert-True (Test-Path $logPath) "Missing log $logPath"
        $raw = Get-Content $logPath -Raw
        Assert-True ($raw -match "ALL BINDINGS VERIFIED SUCCESSFULLY \(0 missing") "$sub missing GameBridge bindings!"
        Assert-True ($raw -match "failed-tolerant=0") "$sub Harmony patch tolerance failure!"
        $errLines = ($raw -split "`n") | Where-Object { $_ -match "\[ERROR\]" }
        Assert-True ($errLines.Count -eq 0) "$sub logged $($errLines.Count) ERROR line(s): $($errLines | Select-Object -First 3)"
    }

    Write-Host ""
    Write-Host "ALL CAMPAIGN HUB CO-OP CHECKS PASSED!"
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
}
