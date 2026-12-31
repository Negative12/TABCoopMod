# run_hetero_soak.ps1
# Tier 1: Loopback + ChaosTransport + Full Heterogeneous CPU/FPU/Worker/FPS/Jank soak test.
# Host runs standard fast config (AVX on, workers=4); Client runs degraded asymmetric config
# (AVX disabled, workers=1, PhysUlp=2, MXCSR=ftz, ~18 FPS + jank spikes, ExtraTickMs).

param(
    [string]$SaveName = "6666_Backup",
    [ValidateSet("Archon", "MultiFaction")][string]$CoopMode = "Archon",
    [int]$HoldTicks = 2400,
    [int]$HoldTimeoutSec = 260,
    [string]$Chaos = "latency=90;jitter=35;loss=0.02;seed=2026",
    [int]$ClientPhysUlp = 2,
    [int]$ClientLogicUlp = 0,
    [int]$ClientWorkers = 1,
    [int]$ClientMinFrameMs = 55,
    [int]$ClientExtraTickMs = 12,
    [string]$ClientJankSpike = "140:3000",
    [switch]$TriggerFinalSwarm,
    [switch]$ScoutWakeupPulse,
    [switch]$UnthrottledCpu,
    [switch]$ConfirmExtMods,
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
    param([scriptblock]$Condition, [int]$TimeoutSec = 60, [int]$IntervalMs = 400, [string]$Description = "condition")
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

$tag = "soak_$($SaveName)_$($CoopMode)"
$hostLog = Join-Path $GameDir "TABCoopMod.${tag}_host.log"
$clientLog = Join-Path $GameDir "TABCoopMod.${tag}_client.log"
Remove-Item $hostLog, $clientLog -Force -ErrorAction SilentlyContinue

$logicalCores = [Environment]::ProcessorCount
if ($UnthrottledCpu) {
    $hostMask = 0
    $clientMask = 0
    $ClientWorkers = 4
    $ClientMinFrameMs = 0
    $ClientExtraTickMs = 0
    $ClientJankSpike = ""
} else {
    $hostMask = if ($logicalCores -ge 8) { 0x0F } else { 0 }
    $clientMask = if ($logicalCores -ge 8) { (3 -shl ($logicalCores - 2)) } else { 0 }
}

function Start-Peer {
    param([string]$RoleName, [int]$Port, [bool]$IsHeteroClient, [int]$Affinity)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.WorkingDirectory = $GameDir
    $psi.UseShellExecute = $false
    foreach ($k in @(
        "TABCOOP_TEST", "COMPlus_EnableAVX", "COMPlus_EnableAVX2", "COMPlus_EnableFMA", "COMPlus_EnableSSE41",
        "TABCOOP_HETERO_PHYS_ULP", "TABCOOP_HETERO_LOGIC_ULP", "TABCOOP_HETERO_MXCSR", "TABCOOP_SIM_MIN_FRAME_MS",
        "TABCOOP_SIM_EXTRA_TICK_MS", "TABCOOP_SIM_JANK_SPIKE", "TABCOOP_PARALLEL_WORKERS", "TABCOOP_VERBOSE_LOG"
    )) {
        $psi.EnvironmentVariables.Remove($k)
    }

    $psi.EnvironmentVariables["TABCOOP_CONTROL_PORT"] = "$Port"
    $psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = "0"
    $psi.EnvironmentVariables["TABCOOP_ROLE"] = $RoleName
    $psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = "TABCoopMod.$RoleName.log"
    $psi.EnvironmentVariables["TABCOOP_CHAOS"] = $Chaos
    $psi.EnvironmentVariables["TABCOOP_PERF_DIAG"] = "1"
    if (-not $UnthrottledCpu) {
        $psi.EnvironmentVariables["TABCOOP_VERBOSE_LOG"] = "1"
    }
    if ($TriggerFinalSwarm) {
        $psi.EnvironmentVariables["TABCOOP_CC_INVULN"] = "1"
    }

    if ($IsHeteroClient) {
        if (-not $UnthrottledCpu) {
            $psi.EnvironmentVariables["COMPlus_EnableAVX"] = "0"
            $psi.EnvironmentVariables["COMPlus_EnableAVX2"] = "0"
            $psi.EnvironmentVariables["COMPlus_EnableFMA"] = "0"
            $psi.EnvironmentVariables["COMPlus_EnableSSE41"] = "0"
        }
        $psi.EnvironmentVariables["TABCOOP_PARALLEL_WORKERS"] = "$ClientWorkers"
        $psi.EnvironmentVariables["TABCOOP_HETERO_PHYS_ULP"] = "$ClientPhysUlp"
        if ($ClientLogicUlp -gt 0) { $psi.EnvironmentVariables["TABCOOP_HETERO_LOGIC_ULP"] = "$ClientLogicUlp" }
        $psi.EnvironmentVariables["TABCOOP_HETERO_MXCSR"] = "ftz"
        if ($ClientMinFrameMs -gt 0) { $psi.EnvironmentVariables["TABCOOP_SIM_MIN_FRAME_MS"] = "$ClientMinFrameMs" }
        if ($ClientExtraTickMs -gt 0) { $psi.EnvironmentVariables["TABCOOP_SIM_EXTRA_TICK_MS"] = "$ClientExtraTickMs" }
        if ($ClientJankSpike) {
            $psi.EnvironmentVariables["TABCOOP_SIM_JANK_SPIKE"] = $ClientJankSpike
        }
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
    Write-Host "[Tier1] Launching Host (27901) for '$SaveName' ($CoopMode)..."
    $hProc = Start-Peer -RoleName "${tag}_host" -Port 27901 -IsHeteroClient $false -Affinity 0
    Wait-Until -TimeoutSec 60 -Description "Host mainMenuReady" -Condition {
        $h = Try-Control 27901 "lobby_state"
        return ($h -and $h.mainMenuReady)
    } | Out-Null

    Write-Host "[Tier1] Launching Hetero Client (27902)..."
    $cProc = Start-Peer -RoleName "${tag}_client" -Port 27902 -IsHeteroClient $true -Affinity 0
    Wait-Until -TimeoutSec 60 -Description "Client mainMenuReady" -Condition {
        $c = Try-Control 27902 "lobby_state"
        return ($c -and $c.mainMenuReady)
    } | Out-Null

    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    $curMode = (Invoke-Control 27901 "lobby_state").coopGameMode
    if ($curMode -ne $CoopMode) {
        Invoke-Control 27901 "lobby_action" @{ action = "toggle_game_mode" } | Out-Null
    }

    Invoke-Control 27902 "open_lobby" | Out-Null
    Invoke-Control 27902 "lobby_action" @{ action = "join_loopback" } | Out-Null
    Wait-Until -TimeoutSec 20 -Description "Client joined lobby" -Condition {
        $c = Try-Control 27902 "lobby_state"
        return ($c -and $c.peers.Count -eq 2)
    } | Out-Null

    $hs0 = Invoke-Control 27901 "lobby_state"
    $cs0 = Invoke-Control 27902 "lobby_state"
    if ($hs0.hasExternalModsConflict -or $cs0.hasExternalModsConflict) {
        Write-Host "[Tier1] ExternalModsConflict detected: Host='$($hs0.externalModsSummary)' | Client='$($cs0.externalModsSummary)'"
        if ($hs0.externalModsWarningDetail) { Write-Host "[Tier1] WarningDetail: $($hs0.externalModsWarningDetail)" }
        if ($ConfirmExtMods) {
            Write-Host "[Tier1] Confirming Tier B/C external mods on Host & Client (-ConfirmExtMods)..."
            Invoke-Control 27901 "lobby_action" @{ action = "confirm_ext_mods" } | Out-Null
            Invoke-Control 27902 "lobby_action" @{ action = "confirm_ext_mods" } | Out-Null
        }
    }

    Invoke-Control 27902 "lobby_action" @{ action = "toggle_ready" } | Out-Null
    Wait-Until -TimeoutSec 10 -Description "Host canStart" -Condition { (Invoke-Control 27901 "lobby_state").canStart } | Out-Null

    Write-Host "[Tier1] Loading save '$SaveName'..."
    Invoke-Control 27901 "lobby_action" @{ action = "load_save"; save = $SaveName } | Out-Null

    Wait-Until -TimeoutSec 150 -IntervalMs 600 -Description "Both entered synced level" -Condition {
        $h = Try-Control 27901 "lobby_state"
        $c = Try-Control 27902 "lobby_state"
        return ($h -and $c -and $h.inLevel -and -not $h.loading -and $c.inLevel -and -not $c.loading)
    } | Out-Null
    if ($hostMask -gt 0) { try { $hProc.ProcessorAffinity = [IntPtr]$hostMask } catch { } }
    if ($clientMask -gt 0) { try { $cProc.ProcessorAffinity = [IntPtr]$clientMask } catch { } }
    Start-Sleep -Milliseconds 1000

    if ($TriggerFinalSwarm) {
        Write-Host "[Tier1] Enabling CC invulnerability & triggering Final Swarm..."
        Try-Control 27901 "set_cc_invuln" @{ enabled = $true } | Out-Null
        Try-Control 27902 "set_cc_invuln" @{ enabled = $true } | Out-Null
        Invoke-Control 27901 "trigger_final_swarm" @{} -TimeoutMs 120000 | Out-Null
    }

    $gs0 = Invoke-Control 27901 "game_state"
    $startTick = [int]$gs0.tick
    $targetTick = $startTick + $HoldTicks
    Write-Host "[Tier1] Running soak from tick $startTick -> $targetTick (delta=$HoldTicks ticks)..."

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $pulseIdx = 0
    while ($sw.Elapsed.TotalSeconds -lt $HoldTimeoutSec) {
        Start-Sleep -Seconds 4
        if ($hProc.HasExited -or $cProc.HasExited) {
            Write-Warning "[Tier1] Process exited early! HostExited=$($hProc.HasExited), ClientExited=$($cProc.HasExited)"
            break
        }
        $gh = Try-Control 27901 "game_state"
        $gc = Try-Control 27902 "game_state"
        if (-not $gh) { continue }
        $curH = [int]$gh.tick
        $curC = if ($gc) { [int]$gc.tick } else { -1 }
        $hMspt = if ($null -ne $gh.mspt) { $gh.mspt } else { "?" }
        $cMspt = if ($gc -and $null -ne $gc.mspt) { $gc.mspt } else { "?" }
        $ents = if ($null -ne $gh.entityCount) { $gh.entityCount } else { "?" }
        Write-Host ("   [Soak {0,5:F1}s] HostTick={1} ClientTick={2} (target={3}, ents={4}, H_tps={5}({6}ms), C_tps={7}({8}ms))" -f `
            $sw.Elapsed.TotalSeconds, $curH, $curC, $targetTick, $ents, $gh.tps, $hMspt, $(if ($gc) { $gc.tps } else { "?" }), $cMspt)

        if ($ScoutWakeupPulse -and ($pulseIdx % 2 -eq 0)) {
            $units = (Try-Control 27901 "list_entities" @{ typeContains = "Ranger"; onlyPlayer = $true; limit = 8 }).entities
            if (-not $units -or $units.Count -eq 0) {
                $units = (Try-Control 27901 "list_entities" @{ typeContains = "Soldier"; onlyPlayer = $true; limit = 8 }).entities
            }
            if ($units -and $units.Count -gt 0) {
                $u0 = $units[0]
                $offset = if (($pulseIdx % 4) -eq 0) { 10.0 } else { -10.0 }
                $ids = @($units | ForEach-Object { [uint64]$_.id })
                Try-Control 27901 "move_units" @{ ids = $ids; x = ([double]$u0.x + $offset); y = ([double]$u0.y + $offset); attack = $true } | Out-Null
            }
        }
        $pulseIdx++

        if ($curH -ge $targetTick) { break }
    }
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
}

Write-Host ""
Write-Host "==================== TIER 1 SOAK DIAGNOSTICS ($SaveName / $CoopMode) ===================="
foreach ($pair in @(@("HOST", $hostLog), @("CLIENT", $clientLog))) {
    $role = $pair[0]; $p = $pair[1]
    if (-not (Test-Path $p)) { Write-Host "[$role] MISSING LOG: $p"; continue }
    $errs = @(Select-String -Path $p -Pattern "\[ERROR\]" -SimpleMatch)
    $resyncs = @(Select-String -Path $p -Pattern "Auto-resync triggered|HARD DESYNC DETECTED")
    $idDrifts = @(Select-String -Path $p -Pattern "ID COUNTER DRIFT")
    $idCols = @(Select-String -Path $p -Pattern "ID-collision guard tripped")
    $matches = @(Select-String -Path $p -Pattern "\[StateChecksum\].*MATCH")
    $transients = @(Select-String -Path $p -Pattern "TRANSIENT STATE DRIFT")
    $midpoints = @(Select-String -Path $p -Pattern "\[ZombieMidpoint\]")
    $adaptive = @(Select-String -Path $p -Pattern "\[AdaptivePhys\]")
    $posStats = @(Select-String -Path $p -Pattern "\[PosDriftStats\]|\[AsyncPosAlign\]")
    $perfs = @(Select-String -Path $p -Pattern "\[Perf\] tick=")

    Write-Host ("[{0}] Errors={1}, AutoResync/HardDesync={2}, IdCounterDrift={3}, IdCollisionGuard={4}, ChecksumMATCH={5}, TransientDrift={6}" -f `
        $role, $errs.Count, $resyncs.Count, $idDrifts.Count, $idCols.Count, $matches.Count, $transients.Count)
    foreach ($r in ($resyncs | Select-Object -First 8)) { Write-Host "   RESYNC/HARD: $($r.Line)" }
    foreach ($d in ($idDrifts | Select-Object -First 6)) { Write-Host "   ID_DRIFT   : $($d.Line)" }
    foreach ($m in ($midpoints | Select-Object -Last 4)) { Write-Host "   MIDPOINT   : $($m.Line)" }
    foreach ($a in $adaptive) { Write-Host "   ADAPT_PHYS : $($a.Line)" }
    foreach ($pf in ($perfs | Select-Object -Last 5)) { Write-Host "   PERF       : $($pf.Line)" }
    foreach ($ps in ($posStats | Select-Object -Last 4)) { Write-Host "   DRIFT_STAT : $($ps.Line)" }
    foreach ($e in ($errs | Select-Object -First 6)) { Write-Host "   ERROR      : $($e.Line)" }
}
