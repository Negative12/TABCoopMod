param(
    [string]$GameDir = "",
    [string]$OutputRoot = "",
    [int]$BootTimeoutSec = 45,
    [int]$LoadTimeoutSec = 100
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
$WorkspaceRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $WorkspaceRoot "examples\TABCoop_MapAuthor_SDK_v1"
}

function Invoke-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{}, [int]$TimeoutMs = 20000)
    $client = New-Object System.Net.Sockets.TcpClient
    $client.ReceiveTimeout = $TimeoutMs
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
    $psi.EnvironmentVariables.Remove("TABCOOP_AUTO_LOAD_SAVE")
    $psi.EnvironmentVariables.Remove("TABCOOP_TEST")
    return [System.Diagnostics.Process]::Start($psi)
}

function Stop-AllGames {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
}

function Resolve-PopupBothPeers {
    param([int]$HostOpt = 0, [int]$ClientOpt = 0, [int]$TimeoutSec = 25)
    $ph = Wait-Until -TimeoutSec $TimeoutSec -IntervalMs 200 -Description "Host popup visible" -Condition {
        $a = Try-Control 27901 "get_custom_popup_state"
        if ($a -and $a.hasPopup) { return $a }
        return $null
    }
    Wait-Until -TimeoutSec $TimeoutSec -IntervalMs 200 -Description "Client popup matches epoch $($ph.epochId)" -Condition {
        $b = Try-Control 27902 "get_custom_popup_state"
        return ($b -and $b.hasPopup -and $b.epochId -eq $ph.epochId)
    } | Out-Null

    Invoke-Control 27901 "submit_custom_popup_choice" @{ optionIndex = $HostOpt; isCancel = $false } | Out-Null
    if ($ph.isPerPlayer) {
        Invoke-Control 27902 "submit_custom_popup_choice" @{ optionIndex = $ClientOpt; isCancel = $false } | Out-Null
    }

    Wait-Until -TimeoutSec $TimeoutSec -IntervalMs 200 -Description "popup epoch $($ph.epochId) resolved on both peers" -Condition {
        $a = Try-Control 27901 "get_custom_popup_state"
        $b = Try-Control 27902 "get_custom_popup_state"
        return ($a -and $b -and (-not $a.hasPopup -or $a.epochId -ne $ph.epochId) -and (-not $b.hasPopup -or $b.epochId -ne $ph.epochId))
    } | Out-Null

    return $ph
}

$exePath = Join-Path $GameDir "TheyAreBillions.exe"
$shotRoot = Join-Path $WorkspaceRoot "tabcoop_shots"
$hostLog = Join-Path $GameDir "TABCoopMod.sdk_host.log"
$clientLog = Join-Path $GameDir "TABCoopMod.sdk_client.log"

Stop-AllGames
foreach ($lf in @($hostLog, $clientLog)) {
    if (Test-Path $lf) { Remove-Item $lf -Force -ErrorAction SilentlyContinue }
}

try {
    Write-Host "`n=== AUTHOR SDK v1 EXAMPLE PACK: GENERATION & LIVE 2P VERIFICATION ==="
    $hostProc = Start-TabInstance -Role "sdk_host" -Port 27901
    Start-Sleep -Milliseconds 1500
    $clientProc = Start-TabInstance -Role "sdk_client" -Port 27902

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Host & Client mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Write-Host "[1/6] Generating Demo 1 & Demo 2 (.TABProject + .TABLevel + Strings.csv) to $OutputRoot..."
    $genRes = Invoke-Control 27901 "generate_author_sdk_examples" @{ outputRoot = $OutputRoot } -TimeoutMs 60000
    Assert-True ([bool]$genRes.ok) "generate_author_sdk_examples returned ok=false"

    $d1 = $genRes.demo1
    $d2 = $genRes.demo2
    Assert-True ([bool]$d1.fileInfoOk -and [bool]$d1.levelReadOk -and [bool]$d1.projectReadOk) "Demo 1 serialization/deserialization failed"
    Assert-True ([bool]$d1.analyzedForceRandom -and [bool]$d1.analyzedAllowMultiFaction) "Demo 1 should allow random Multi-Faction"
    Assert-True ($d1.customCommandId -eq "TABCOOP_SDK_SUPPLY_REQ") "Demo 1 customCommandId mismatch: $($d1.customCommandId)"

    Assert-True ([bool]$d2.fileInfoOk -and [bool]$d2.levelReadOk -and [bool]$d2.projectReadOk) "Demo 2 serialization/deserialization failed"
    Assert-True ((-not [bool]$d2.analyzedForceRandom) -and [bool]$d2.analyzedForceMultiFaction -and [bool]$d2.analyzedHandCraftedMF) "Demo 2 preset Multi-Faction profile mismatch"
    Assert-True ([int]$d2.entityCount -gt 40) "Demo 2 entityCount too small ($($d2.entityCount)): MapDrawer baked resources/trees/zombies appear missing!"

    $v1 = Invoke-Control 27901 "verify_custom_level" @{ path = $d1.tabLevelPath }
    $v2 = Invoke-Control 27901 "verify_custom_level" @{ path = $d2.tabLevelPath }
    Assert-True ([bool]$v1.validInfoLoaded -and [int]$v1.levelNCells -eq 256) "Demo 1 verify_custom_level failed"
    Assert-True ([bool]$v2.validInfoLoaded -and [int]$v2.levelNCells -eq 256) "Demo 2 verify_custom_level failed"
    Write-Host "   [PASS] Generated & validated both .TABProject and .TABLevel packages."

    # ------------------------------------------------------------------------
    # Part A: Verify Demo 1 in 2P Multi-Faction Mode (6H PerPlayer + 12H SharedVote)
    # ------------------------------------------------------------------------
    Write-Host "[2/6] Setting up 2P Multi-Faction loopback lobby for Demo 1..."
    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "toggle_game_mode" } | Out-Null
    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null

    Wait-Until -TimeoutSec 15 -Description "Client joined Demo 1 room" -Condition {
        $c = Try-Control 27902 "lobby_state"
        return ($c -and $c.peers.Count -eq 2 -and $c.coopGameMode -eq "MultiFaction")
    } | Out-Null

    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart Demo 1" -Condition {
        $h = Try-Control 27901 "lobby_state"
        return ($h -and $h.canStart)
    } | Out-Null

    Write-Host "[3/6] Launching Demo 1 & verifying ScriptOnGameStart + 6H PerPlayer + 12H SharedVote..."
    $s1 = Invoke-Control 27901 "start_custom_level" @{ path = $d1.tabLevelPath; seed = 71001; theme = "BR" } -TimeoutMs 120000
    Assert-True ([bool]$s1.ok) "Demo 1 start_custom_level failed"

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both peers entered Demo 1" -Condition {
        $lh = Try-Control 27901 "lobby_state"
        $lc = Try-Control 27902 "lobby_state"
        if ($lh -and -not $lh.inLevel) { Try-Control 27901 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        if ($lc -and -not $lc.inLevel) { Try-Control 27902 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        return ($lh -and $lc -and $lh.inLevel -and -not $lh.loading -and $lc.inLevel -and -not $lc.loading)
    } | Out-Null

    # Check startGridMobility=0 (neutral!) respected
    $tech1 = Invoke-Control 27901 "coop_tech_diag"
    Assert-True ((-not [bool]$tech1.p1GridMobility) -and (-not [bool]$tech1.p2GridMobility)) "Demo 1 specified startGridMobility=0, expected GridMobility NOT auto-unlocked"

    # Resolve ScriptOnGameStart probe dialog
    $pStart = Resolve-PopupBothPeers -HostOpt 0 -ClientOpt 0 -TimeoutSec 25
    Write-Host "   [Demo 1 Start Probe] epoch=$($pStart.epochId), title='$($pStart.title)'"

    Invoke-Control 27901 "set_paused" @{ paused = $false } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 10.0 } | Out-Null

    # Wait for 6H PerPlayer popup and pick different options on P1 (opt 0: +200 Gold +10 Wood) & P2 (opt 1: +2 Rangers)
    $p6h = Resolve-PopupBothPeers -HostOpt 0 -ClientOpt 1 -TimeoutSec 40
    Assert-True ([bool]$p6h.isPerPlayer) "Demo 1 6H choice MUST be PerPlayer"
    Assert-True (@($p6h.options).Count -eq 2) "Demo 1 6H expected 2 options"
    Write-Host "   [Demo 1 6H PerPlayer PASS] P1 picked opt 0, P2 picked opt 1 independently (title='$($p6h.title)')."

    # Wait for 12H SharedVote popup and vote opt 1 (ALL: +150 Gold & +1 Soldier bonus)
    Invoke-Control 27901 "set_game_speed" @{ speed = 10.0 } | Out-Null
    $p12h = Resolve-PopupBothPeers -HostOpt 1 -ClientOpt 1 -TimeoutSec 40
    Assert-True (-not [bool]$p12h.isPerPlayer) "Demo 1 12H choice MUST be SharedVote"
    Assert-True (@($p12h.options).Count -eq 2) "Demo 1 12H expected 2 options"
    Write-Host "   [Demo 1 12H SharedVote PASS] Team voted SharedVote opt 1 (title='$($p12h.title)')."

    # Advance 25 ticks cleanly and check matching ledgers
    Invoke-Control 27901 "set_game_speed" @{ speed = 1.0 } | Out-Null
    $gs1 = Invoke-Control 27901 "game_state"
    $tgt1 = [int]$gs1.tick + 25
    Wait-Until -TimeoutSec 20 -IntervalMs 200 -Description "Demo 1 advance 25 ticks" -Condition {
        $gh = Try-Control 27901 "game_state"
        $gc = Try-Control 27902 "game_state"
        return ($gh -and $gc -and [int]$gh.tick -ge $tgt1 -and [int]$gc.tick -ge $tgt1)
    } | Out-Null

    $fs1H = Invoke-Control 27901 "faction_state"
    $fs1C = Invoke-Control 27902 "faction_state"
    foreach ($pidSlot in @(1, 2)) {
        $hp = $fs1H.players | Where-Object { [int]$_.playerId -eq $pidSlot } | Select-Object -First 1
        $cp = $fs1C.players | Where-Object { [int]$_.playerId -eq $pidSlot } | Select-Object -First 1
        Assert-True ($hp.gold -eq $cp.gold -and $hp.wood -eq $cp.wood -and $hp.bonusEntityTotal -eq $cp.bonusEntityTotal) `
            "Demo 1 P$pidSlot mismatch H(G=$($hp.gold),B=$($hp.bonusEntityTotal)) vs C(G=$($cp.gold),B=$($cp.bonusEntityTotal))"
    }
    Write-Host "   [Demo 1 Ledger Sync OK]"

    # ------------------------------------------------------------------------
    # Part B: Restart fresh Host/Client and verify Demo 2 (Preset Multi-Base)
    # ------------------------------------------------------------------------
    Write-Host "[4/6] Restarting fresh 2P session (with default Archon lobby to also test forceMultiFaction=true auto-switch)..."
    Stop-AllGames
    $hostProc = Start-TabInstance -Role "sdk_host" -Port 27901
    Start-Sleep -Milliseconds 1500
    $clientProc = Start-TabInstance -Role "sdk_client" -Port 27902

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "Host & Client mainMenuReady for Demo 2" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.mainMenuReady -and $c.mainMenuReady)
    } | Out-Null

    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    # Intentionally leave room in Archon to prove Demo 2's forceMultiFaction=true auto-switches!
    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null

    Wait-Until -TimeoutSec 15 -Description "Client joined Demo 2 room" -Condition {
        $c = Try-Control 27902 "lobby_state"
        return ($c -and $c.peers.Count -eq 2)
    } | Out-Null

    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart Demo 2" -Condition {
        $h = Try-Control 27901 "lobby_state"
        return ($h -and $h.canStart)
    } | Out-Null

    Write-Host "[5/6] Launching Demo 2 & verifying TABCOOP_CC_P2 upgrade, P3 cleanup, and TABCOOP_OWNER_P1/P2 separation..."
    $s2 = Invoke-Control 27901 "start_custom_level" @{ path = $d2.tabLevelPath; seed = 72002; theme = "BR" } -TimeoutMs 120000
    Assert-True ([bool]$s2.ok) "Demo 2 start_custom_level failed"

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both peers entered Demo 2" -Condition {
        $lh = Try-Control 27901 "lobby_state"
        $lc = Try-Control 27902 "lobby_state"
        if ($lh -and -not $lh.inLevel) { Try-Control 27901 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        if ($lc -and -not $lc.inLevel) { Try-Control 27902 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        return ($lh -and $lc -and $lh.inLevel -and -not $lh.loading -and $lc.inLevel -and -not $lc.loading)
    } | Out-Null

    $tech2 = Invoke-Control 27901 "coop_tech_diag"
    Assert-True ([bool]$tech2.isMultiFaction) "Demo 2 should have auto-enabled MultiFaction via forceMultiFaction=true"

    $ccs2H = (Invoke-Control 27901 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true; limit = 10 }).entities
    $ccs2C = (Invoke-Control 27902 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true; limit = 10 }).entities
    $cc2_1 = $ccs2H | Where-Object { [int]$_.owner -eq 1 } | Select-Object -First 1
    $cc2_2 = $ccs2H | Where-Object { [int]$_.owner -eq 2 } | Select-Object -First 1
    $cc2_3 = $ccs2H | Where-Object { [int]$_.owner -eq 3 } | Select-Object -First 1
    Assert-True ($ccs2H.Count -eq 2 -and $ccs2C.Count -eq 2) "Demo 2 expected exactly 2 CommandCenters in 2P (got H=$($ccs2H.Count), C=$($ccs2C.Count))"
    Assert-True ($null -ne $cc2_1 -and $null -ne $cc2_2 -and $null -eq $cc2_3) "Expected P1 & P2 CCs and NO P3 CC"

    # Verify unused TABCOOP_OWNER_P3 starter entities removed and P1 & P2 each have 2 Tents + 1 WoodTower + 4 Rangers
    $tentsH = (Invoke-Control 27901 "list_entities" @{ typeContains = "TentHouse"; onlyPlayer = $true; limit = 30 }).entities
    $rangersH = (Invoke-Control 27901 "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 30 }).entities
    $towersH = (Invoke-Control 27901 "list_entities" @{ typeContains = "WatchTowerWood"; onlyPlayer = $true; limit = 30 }).entities
    $tP1 = @($tentsH | Where-Object { [int]$_.owner -eq 1 }).Count
    $tP2 = @($tentsH | Where-Object { [int]$_.owner -eq 2 }).Count
    $tP3 = @($tentsH | Where-Object { [int]$_.owner -eq 3 }).Count
    $rP1 = @($rangersH | Where-Object { [int]$_.owner -eq 1 }).Count
    $rP2 = @($rangersH | Where-Object { [int]$_.owner -eq 2 }).Count
    $rP3 = @($rangersH | Where-Object { [int]$_.owner -eq 3 }).Count
    $wP1 = @($towersH | Where-Object { [int]$_.owner -eq 1 }).Count
    $wP2 = @($towersH | Where-Object { [int]$_.owner -eq 2 }).Count
    Assert-True ($tP1 -eq 2 -and $tP2 -eq 2 -and $tP3 -eq 0) "Demo 2 Tent ownership mismatch P1=$tP1 P2=$tP2 P3=$tP3"
    Assert-True ($rP1 -eq 4 -and $rP2 -eq 4 -and $rP3 -eq 0) "Demo 2 Ranger ownership mismatch P1=$rP1 P2=$rP2 P3=$rP3"
    Assert-True ($wP1 -eq 1 -and $wP2 -eq 1) "Demo 2 WoodTower ownership mismatch P1=$wP1 P2=$wP2"
    Write-Host ("   [PASS] Demo 2 preset bases: P1=({0},{1}) P2=({2},{3}), Tents=2/2/0, Towers=1/1, Rangers=4/4/0." -f $cc2_1.x, $cc2_1.y, $cc2_2.x, $cc2_2.y)

    # Resolve startup popup & advance 40 ticks cleanly
    Resolve-PopupBothPeers -HostOpt 0 -ClientOpt 0 -TimeoutSec 25 | Out-Null
    Invoke-Control 27901 "set_paused" @{ paused = $false } | Out-Null
    Invoke-Control 27901 "set_game_speed" @{ speed = 2.0 } | Out-Null
    $gs2 = Invoke-Control 27901 "game_state"
    $tgt2 = [int]$gs2.tick + 40
    Wait-Until -TimeoutSec 25 -IntervalMs 200 -Description "Demo 2 advance 40 ticks cleanly" -Condition {
        $gh = Try-Control 27901 "game_state"
        $gc = Try-Control 27902 "game_state"
        return ($gh -and $gc -and [int]$gh.tick -ge $tgt2 -and [int]$gc.tick -ge $tgt2)
    } | Out-Null

    Write-Host "[6/6] Shutting down and checking Host/Client logs..."
    Stop-AllGames
    Start-Sleep -Milliseconds 500

    foreach ($pair in @(@("Host", $hostLog), @("Client", $clientLog))) {
        $label = $pair[0]
        $path = $pair[1]
        Assert-True (Test-Path $path) "Missing log $path"
        $raw = Get-Content -Path $path -Raw -Encoding UTF8
        Assert-True ($raw.Contains("ALL BINDINGS VERIFIED SUCCESSFULLY (0 missing")) "$label missing verified 0 missing bindings"
        Assert-True ($raw.Contains("failed-tolerant=0")) "$label expected Harmony failed-tolerant=0"
        $desyncs = Select-String -Path $path -Pattern "CHECKSUM MISMATCH|DESYNC" -ErrorAction SilentlyContinue
        Assert-True (($null -eq $desyncs) -or (@($desyncs).Count -eq 0)) "$label reported desync/checksum mismatch!"
        Write-Host "   [Log OK] ${label}: 0 missing bindings, failed-tolerant=0, 0 desyncs."
    }

    Write-Host "`n[PASS] verify_author_sdk_examples completed cleanly!"
}
finally {
    Stop-AllGames
}
