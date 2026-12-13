param(
    [string]$GameDir = "",
    [string]$CustomLevelPath = "D:\Program Files (x86)\Steam\steamapps\workshop\content\644930\1559552741\CustomLevel.TABLevel",
    [int]$BootTimeoutSec = 45,
    [int]$LoadTimeoutSec = 100
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir

function Invoke-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{}, [int]$TimeoutMs = 15000)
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

function Resolve-AnyStartupModals {
    param([int]$MaxModals = 6)
    for ($round = 0; $round -lt $MaxModals; $round++) {
        $ph = Try-Control 27901 "get_custom_popup_state"
        $pc = Try-Control 27902 "get_custom_popup_state"
        if (-not (($ph -and $ph.hasPopup) -or ($pc -and $pc.hasPopup))) {
            Start-Sleep -Milliseconds 300
            $ph = Try-Control 27901 "get_custom_popup_state"
            $pc = Try-Control 27902 "get_custom_popup_state"
            if (-not (($ph -and $ph.hasPopup) -or ($pc -and $pc.hasPopup))) {
                break
            }
        }

        Wait-Until -TimeoutSec 20 -IntervalMs 200 -Description "both peers observe startup popup" -Condition {
            $a = Try-Control 27901 "get_custom_popup_state"
            $b = Try-Control 27902 "get_custom_popup_state"
            return ($a -and $b -and $a.hasPopup -and $b.hasPopup -and $a.epochId -eq $b.epochId)
        } | Out-Null

        $ph = Invoke-Control 27901 "get_custom_popup_state"
        Write-Host ("   [Startup Modal #{0}] epoch={1}, perPlayer={2}, title='{3}', options={4}" -f ($round + 1), $ph.epochId, $ph.isPerPlayer, $ph.title, ($ph.options -join " | "))
        Invoke-Control 27901 "submit_custom_popup_choice" @{ optionIndex = 0; isCancel = $false } | Out-Null
        if ($ph.isPerPlayer) {
            Invoke-Control 27902 "submit_custom_popup_choice" @{ optionIndex = 0; isCancel = $false } | Out-Null
        }

        Wait-Until -TimeoutSec 20 -IntervalMs 200 -Description "startup popup epoch $($ph.epochId) cleared on both peers" -Condition {
            $a = Try-Control 27901 "get_custom_popup_state"
            $b = Try-Control 27902 "get_custom_popup_state"
            return ($a -and $b -and (-not $a.hasPopup -or $a.epochId -ne $ph.epochId) -and (-not $b.hasPopup -or $b.epochId -ne $ph.epochId))
        } | Out-Null
    }
}

Assert-True (Test-Path $CustomLevelPath) "CustomLevel not found at $CustomLevelPath"
$exePath = Join-Path $GameDir "TheyAreBillions.exe"
$shotRoot = Join-Path (Get-Location) "tabcoop_shots"
$hostLog = Join-Path $GameDir "TABCoopMod.50days_host.log"
$clientLog = Join-Path $GameDir "TABCoopMod.50days_client.log"

Stop-AllGames
foreach ($lf in @($hostLog, $clientLog)) {
    if (Test-Path $lf) { Remove-Item $lf -Force -ErrorAction SilentlyContinue }
}

try {
    Write-Host "`n=== 50 DAYS CHALLENGE (1559552741) 2P MULTI-FACTION BALANCED VERIFICATION ==="
    $hostProc = Start-TabInstance -Role "50days_host" -Port 27901
    Start-Sleep -Milliseconds 1500
    $clientProc = Start-TabInstance -Role "50days_client" -Port 27902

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

    Wait-Until -TimeoutSec 15 -Description "Client joined MultiFaction room" -Condition {
        $c = Try-Control 27902 "lobby_state"
        return ($c -and $c.peers.Count -eq 2 -and $c.coopGameMode -eq "MultiFaction")
    } | Out-Null

    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart" -Condition {
        $h = Try-Control 27901 "lobby_state"
        return ($h -and $h.canStart)
    } | Out-Null

    Write-Host "[1/5] Launching 50 Days Challenge ($CustomLevelPath)..."
    $startRes = Invoke-Control 27901 "start_custom_level" @{ path = $CustomLevelPath; seed = 50505; theme = "BR" } -TimeoutMs 120000
    Assert-True ([bool]$startRes.ok) "start_custom_level returned ok=false"

    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "Both peers entered synced CustomLevel" -Condition {
        $lh = Try-Control 27901 "lobby_state"
        $lc = Try-Control 27902 "lobby_state"
        if ($lh -and -not $lh.inLevel) { Try-Control 27901 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        if ($lc -and -not $lc.inLevel) { Try-Control 27902 "lobby_action" @{ action = "kick_fade" } | Out-Null }
        return ($lh -and $lc -and $lh.inLevel -and -not $lh.loading -and $lc.inLevel -and -not $lc.loading)
    } | Out-Null

    Write-Host "[2/5] Verifying Multi-Faction 2-CC layout + startup GridMobility..."
    $ccsH = (Invoke-Control 27901 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true; limit = 10 }).entities
    $ccsC = (Invoke-Control 27902 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true; limit = 10 }).entities
    $cc1 = $ccsH | Where-Object { [int]$_.owner -eq 1 } | Select-Object -First 1
    $cc2 = $ccsH | Where-Object { [int]$_.owner -eq 2 } | Select-Object -First 1
    Assert-True ($null -ne $cc1 -and $null -ne $cc2) "Expected 2 owned CommandCenters on 50 Days MF map (got $($ccsH.Count))"
    Assert-True ($ccsC.Count -eq $ccsH.Count) "Client CC count ($($ccsC.Count)) != Host CC count ($($ccsH.Count))"

    $techH = Invoke-Control 27901 "coop_tech_diag"
    $techC = Invoke-Control 27902 "coop_tech_diag"
    Assert-True ([bool]$techH.isMultiFaction -and [bool]$techC.isMultiFaction) "Both peers must be MultiFaction"
    Assert-True ($techH.balancePreset -eq "Balanced") "Expected Balanced preset, got $($techH.balancePreset)"
    Assert-True ([bool]$techH.p1GridMobility -and [bool]$techH.p2GridMobility -and [bool]$techC.p1GridMobility -and [bool]$techC.p2GridMobility) "Expected startup GridMobility unlocked on both slots"
    Write-Host "   [PASS] 2 CCs placed (P1=$($cc1.x),$($cc1.y), P2=$($cc2.x),$($cc2.y)), GridMobility unlocked on P1 & P2."

    Write-Host "[3/5] Verifying ScriptOnGameStart modal sync..."
    Start-Sleep -Milliseconds 600
    Resolve-AnyStartupModals

    Invoke-Control 27901 "set_paused" @{ paused = $false } | Out-Null
    Invoke-Control 27901 "set_cc_invuln" @{ enabled = $true } | Out-Null
    Invoke-Control 27902 "set_cc_invuln" @{ enabled = $true } | Out-Null

    Write-Host "[4/5] Fast-forwarding to 40h Gift Low ChooseOption..."
    Invoke-Control 27901 "set_game_speed" @{ speed = 12.0 } | Out-Null

    $giftEpoch = $null
    $swGift = [System.Diagnostics.Stopwatch]::StartNew()
    while ($swGift.Elapsed.TotalSeconds -lt 90) {
        $ph = Try-Control 27901 "get_custom_popup_state"
        if ($ph -and $ph.hasPopup) {
            Wait-Until -TimeoutSec 20 -IntervalMs 200 -Description "Client mirrors popup epoch $($ph.epochId)" -Condition {
                $pc = Try-Control 27902 "get_custom_popup_state"
                return ($pc -and $pc.hasPopup -and $pc.epochId -eq $ph.epochId)
            } | Out-Null

            $optCount = if ($ph.options) { @($ph.options).Count } else { 0 }
            Write-Host ("   [In-Game Popup] epoch={0}, perPlayer={1}, title='{2}', opts={3}" -f $ph.epochId, $ph.isPerPlayer, $ph.title, $optCount)
            if ($optCount -ge 2) {
                $giftEpoch = $ph
                break
            }

            Invoke-Control 27901 "submit_custom_popup_choice" @{ optionIndex = 0; isCancel = $false } | Out-Null
            if ($ph.isPerPlayer) {
                Invoke-Control 27902 "submit_custom_popup_choice" @{ optionIndex = 0; isCancel = $false } | Out-Null
            }
            Wait-Until -TimeoutSec 20 -IntervalMs 200 -Description "intermediate popup cleared" -Condition {
                $a = Try-Control 27901 "get_custom_popup_state"
                return ($a -and (-not $a.hasPopup -or $a.epochId -ne $ph.epochId))
            } | Out-Null
            Invoke-Control 27901 "set_game_speed" @{ speed = 12.0 } | Out-Null
        }
        Start-Sleep -Milliseconds 250
    }

    Assert-True ($null -ne $giftEpoch) "Timed out waiting for multi-option ChooseOption (40h Gift Low) popup"
    Assert-True ([bool]$giftEpoch.isPerPlayer) "Expected 40h Gift Low ChooseOption to classify as PerPlayer"

    $preFsH = Invoke-Control 27901 "faction_state"
    $optCnt = @($giftEpoch.options).Count
    $clientOpt = if ($optCnt -ge 2) { 1 } else { 0 }
    Write-Host "   Submitting independent PerPlayer choices: P1=option 0, P2=option $clientOpt..."
    Invoke-Control 27901 "submit_custom_popup_choice" @{ optionIndex = 0; isCancel = $false } | Out-Null
    Invoke-Control 27902 "submit_custom_popup_choice" @{ optionIndex = $clientOpt; isCancel = $false } | Out-Null

    Wait-Until -TimeoutSec 25 -IntervalMs 200 -Description "Gift Low PerPlayer popup resolved on both peers" -Condition {
        $a = Try-Control 27901 "get_custom_popup_state"
        $b = Try-Control 27902 "get_custom_popup_state"
        return ($a -and $b -and (-not $a.hasPopup) -and (-not $b.hasPopup))
    } | Out-Null

    Invoke-Control 27901 "set_game_speed" @{ speed = 1.0 } | Out-Null
    $gs0 = Invoke-Control 27901 "game_state"
    $targetTick = [int]$gs0.tick + 30
    Wait-Until -TimeoutSec 20 -IntervalMs 200 -Description "advance 30 ticks cleanly post-gift" -Condition {
        $gh = Try-Control 27901 "game_state"
        $gc = Try-Control 27902 "game_state"
        return ($gh -and $gc -and [int]$gh.tick -ge $targetTick -and [int]$gc.tick -ge $targetTick)
    } | Out-Null

    Invoke-Control 27901 "set_paused" @{ paused = $true } | Out-Null
    Start-Sleep -Milliseconds 300
    $postFsH = Invoke-Control 27901 "faction_state"
    $postFsC = Invoke-Control 27902 "faction_state"

    foreach ($pidSlot in @(1, 2)) {
        $hPl = $postFsH.players | Where-Object { [int]$_.playerId -eq $pidSlot } | Select-Object -First 1
        $cPl = $postFsC.players | Where-Object { [int]$_.playerId -eq $pidSlot } | Select-Object -First 1
        Assert-True ($null -ne $hPl -and $null -ne $cPl) "Missing P$pidSlot in faction_state"
        Assert-True ($hPl.gold -eq $cPl.gold -and $hPl.wood -eq $cPl.wood -and $hPl.stone -eq $cPl.stone -and $hPl.iron -eq $cPl.iron -and $hPl.oil -eq $cPl.oil -and $hPl.bonusEntityTotal -eq $cPl.bonusEntityTotal) `
            "P$pidSlot ledger mismatch Host(G=$($hPl.gold),Bonus=$($hPl.bonusEntityTotal)) vs Client(G=$($cPl.gold),Bonus=$($cPl.bonusEntityTotal))"
        Write-Host ("   [Sync Ledger P{0}] Gold={1} Wood={2} Stone={3} Iron={4} Oil={5} BonusTotal={6}" -f $pidSlot, $hPl.gold, $hPl.wood, $hPl.stone, $hPl.iron, $hPl.oil, $hPl.bonusEntityTotal)
    }

    Write-Host "[5/5] Shutting down and checking Host/Client logs..."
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

    Write-Host "`n[PASS] verify_50days_custom_level completed cleanly!"
}
finally {
    Stop-AllGames
}
