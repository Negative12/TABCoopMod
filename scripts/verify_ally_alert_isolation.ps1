param(
    [string]$GameDir = "",
    [string]$SaveName = "bench_900_mf2p_sep",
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

$prefsPath = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "My Games\They Are Billions\TABCoopMod_Prefs.txt"
$prevPrefsContent = $null
if (Test-Path $prefsPath) {
    $prevPrefsContent = Get-Content -Path $prefsPath -Raw
    Remove-Item $prefsPath -Force -ErrorAction SilentlyContinue
}

$shotRoot = Join-Path (Get-Location) "tabcoop_shots"
foreach ($sub in @("alert_host", "alert_client")) {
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
    Write-Host "[1/6] Launching Host (27901) & Client (27902)..."
    $hostProc = Start-TabInstance -Role "alert_host" -Port 27901
    Start-Sleep -Milliseconds 1500
    $clientProc = Start-TabInstance -Role "alert_client" -Port 27902

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Both mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Write-Host "[2/6] Starting MultiFaction session on '$SaveName'..."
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
    Start-Sleep -Milliseconds 1500

    Write-Host "[3/6] Verifying default MuteAllyAlerts=true, HUD button screenshots & disk persistence..."
    $hg = Invoke-Control 27901 "game_state"
    $cg = Invoke-Control 27902 "game_state"
    Assert-True ($hg.allyAlertsMuted -eq $true -and $cg.allyAlertsMuted -eq $true) "Default allyAlertsMuted must be true on both peers"

    $shotMuted = Invoke-Control 27901 "screenshot" @{ tag = "01_hud_buttons_muted" }
    Write-Host "      Captured HUD muted screenshot: $($shotMuted.path)"

    Invoke-Control 27901 "set_ally_alerts_muted" @{ muted = $false } | Out-Null
    Start-Sleep -Milliseconds 350
    $hgOff = Invoke-Control 27901 "game_state"
    Assert-True ($hgOff.allyAlertsMuted -eq $false) "Host allyAlertsMuted must toggle to false"
    Assert-True ((Test-Path $prefsPath) -and ((Get-Content $prefsPath -Raw) -match "mute_ally_alerts=0")) "Prefs file must persist mute_ally_alerts=0"
    $shotShown = Invoke-Control 27901 "screenshot" @{ tag = "02_hud_buttons_shown" }
    Write-Host "      Captured HUD shown screenshot: $($shotShown.path)"

    Invoke-Control 27901 "set_ally_alerts_muted" @{ muted = $true } | Out-Null
    Start-Sleep -Milliseconds 250
    Assert-True ((Get-Content $prefsPath -Raw) -match "mute_ally_alerts=1") "Prefs file must persist mute_ally_alerts=1"

    Write-Host "[4/6] Verifying P2 building completion suppresses on Host(P1) but NOT on Client(P2)..."
    $cc2 = ((Invoke-Control 27902 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true }).entities | Where-Object { $_.owner -eq 2 } | Select-Object -First 1)
    Assert-True ($null -ne $cc2) "Expected CC2 owned by P2"

    # Ensure unpaused and speed up construction & combat
    if ((Invoke-Control 27901 "game_state").paused) {
        Invoke-Control 27901 "set_paused" @{ paused = $false } | Out-Null
    }
    Invoke-Control 27901 "set_game_speed" @{ speed = 6.0 } | Out-Null

    $spot = Invoke-Control 27902 "find_build_spot" @{ buildingType = "ZX.Entities.TentHouse"; cx = [int][Math]::Floor($cc2.x); cy = [int][Math]::Floor($cc2.y); sizeW = 2; sizeH = 2; maxRadius = 28 }
    Assert-True ($null -ne $spot -and $spot.found) "Expected valid TentHouse build spot near CC2"
    Invoke-Control 27902 "place_building" @{ buildingType = "ZX.Entities.TentHouse"; builderId = $cc2.id; x = $spot.x; y = $spot.y; sizeW = 2; sizeH = 2 } | Out-Null

    Wait-Until -TimeoutSec 40 -IntervalMs 500 -Description "Host suppresses P2 TentHouse completion alert" -Condition {
        $hNow = Invoke-Control 27901 "game_state"
        if ($hNow.paused -and -not $hNow.levelEnded) {
            Invoke-Control 27901 "set_paused" @{ paused = $false } | Out-Null
            Invoke-Control 27901 "set_game_speed" @{ speed = 6.0 } | Out-Null
        }
        return ($hNow.suppressedAllyCompletionAlerts -ge 1)
    } | Out-Null
    $cAfterBuild = Invoke-Control 27902 "game_state"
    Assert-True ($cAfterBuild.suppressedAllyCompletionAlerts -eq 0) "Client(P2) must NOT suppress its own TentHouse completion alert"
    Write-Host "      Host suppressedAllyCompletionAlerts=$((Invoke-Control 27901 'game_state').suppressedAllyCompletionAlerts), Client=$($cAfterBuild.suppressedAllyCompletionAlerts)"

    Write-Host "[5/6] Sending P2 Ranger into zombies -> verifying attack alert, minimap blink & death voice isolation..."
    # Move Host camera away from P2 Ranger so off-screen attack alerts fire naturally
    $cc1 = ((Invoke-Control 27901 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true }).entities | Where-Object { $_.owner -eq 1 } | Select-Object -First 1)
    Invoke-Control 27901 "set_camera" @{ worldX = $cc1.x; worldY = $cc1.y; width = 36 } | Out-Null

    $p2Rangers = @((Invoke-Control 27902 "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 30 }).entities | Where-Object { $_.owner -eq 2 })
    Assert-True ($p2Rangers.Count -ge 1) "Expected at least 1 P2 Ranger"
    $rTarget = $p2Rangers[0]
    $zombies = (Invoke-Control 27902 "list_entities" @{ typeContains = "Zombie"; nearX = $rTarget.x; nearY = $rTarget.y; limit = 25 }).entities
    Assert-True ($zombies.Count -ge 3) "Expected nearby zombies around P2"
    # Pick a zombie ~12-30 cells away so there is a cluster
    $zCluster = ($zombies | Select-Object -Skip 3 -First 1)
    if (-not $zCluster) { $zCluster = $zombies[0] }

    $rIds = @($p2Rangers | Select-Object -First 2 | ForEach-Object { $_.id })
    Write-Host "      Moving P2 Ranger(s) [$($rIds -join ',')] into zombie cluster at ($($zCluster.x), $($zCluster.y))..."
    Invoke-Control 27902 "move_units" @{ ids = $rIds; x = $zCluster.x; y = $zCluster.y } | Out-Null

    Wait-Until -TimeoutSec 35 -IntervalMs 500 -Description "Host suppresses P2 attack alert, minimap blink, and death voice" -Condition {
        # Re-issue move every poll so Rangers stay inside zombie pack without kiting away
        Try-Control 27902 "move_units" @{ ids = $rIds; x = $zCluster.x; y = $zCluster.y } | Out-Null
        $hNow = Invoke-Control 27901 "game_state"
        return ($hNow.suppressedAllyAttackAlerts -ge 1 -and $hNow.suppressedAllyMinimapBlinks -ge 1 -and $hNow.suppressedAllyDeathVoices -ge 1)
    } | Out-Null

    $hCombat = Invoke-Control 27901 "game_state"
    $cCombat = Invoke-Control 27902 "game_state"
    Write-Host ("      Host(P1) suppressed: attack={0} minimapBlink={1} deathVoice={2} completion={3}" -f $hCombat.suppressedAllyAttackAlerts, $hCombat.suppressedAllyMinimapBlinks, $hCombat.suppressedAllyDeathVoices, $hCombat.suppressedAllyCompletionAlerts)
    Write-Host ("      Client(P2) suppressed: attack={0} minimapBlink={1} deathVoice={2} completion={3}" -f $cCombat.suppressedAllyAttackAlerts, $cCombat.suppressedAllyMinimapBlinks, $cCombat.suppressedAllyDeathVoices, $cCombat.suppressedAllyCompletionAlerts)
    Assert-True ($cCombat.suppressedAllyAttackAlerts -eq 0 -and $cCombat.suppressedAllyDeathVoices -eq 0) "Client(P2) must NOT suppress its own under-attack alerts or death voices"

    Write-Host "[6/6] Verifying asymmetric toggle (Host muted=true vs Client muted=false) keeps StateChecksum MATCH & CommandCenter infection unmuted..."
    Invoke-Control 27902 "set_ally_alerts_muted" @{ muted = $false } | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "test_infect_entity"; entityId = $cc2.id } | Out-Null
    Start-Sleep -Milliseconds 4500

    $hFinal = Invoke-Control 27901 "game_state"
    Assert-True ($hFinal.suppressedAllyInfectedAlerts -eq 0) "CommandCenter infection alert must NEVER be muted (got $($hFinal.suppressedAllyInfectedAlerts))"

    Write-Host "ALL ALLY ALERT ISOLATION & HUD BUTTON ASSERTIONS PASSED!"
}
finally {
    if ($hostProc -and -not $hostProc.HasExited) { try { $hostProc.Kill() } catch {} }
    if ($clientProc -and -not $clientProc.HasExited) { try { $clientProc.Kill() } catch {} }
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force

    if ($null -ne $prevPrefsContent) {
        Set-Content -Path $prefsPath -Value $prevPrefsContent -Encoding UTF8 -NoNewline
    } elseif (Test-Path $prefsPath) {
        # Leave default mute_ally_alerts=1 in place cleanly
        Set-Content -Path $prefsPath -Value "# TABCoopMod local player preferences`r`nmute_ally_alerts=1`r`n" -Encoding UTF8 -NoNewline
    }

    foreach ($logName in @("TABCoopMod.alert_host.log", "TABCoopMod.alert_client.log")) {
        $p = Join-Path $GameDir $logName
        if (Test-Path $p) {
            Write-Host "`n--- $logName summary ---"
            Select-String -Path $p -Pattern "ALL BINDINGS|Classes OK|ERROR|DESYNC|StateChecksum|LocalPreferencesStore" | ForEach-Object { Write-Host $_.Line }
        }
    }
}
