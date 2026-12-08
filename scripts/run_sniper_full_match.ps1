# run_sniper_full_match.ps1
# Runs a complete NATURAL match from Day 0 through natural end (Victory / Defeat / Safety Timeout)
# without forcing waves/timers (NO trigger_final_swarm). Continuously injects dense mixed player commands
# across Host and Client(s) and compiles full chronological drift & reload telemetry for follow-up fixes.

param(
    [ValidateSet("archon2p", "mf2p", "mf3p")]
    [string]$Mode = "archon2p",
    [string]$SaveName = "",
    [ValidateSet("Separated", "Clustered")]
    [string]$SpawnMode = "Separated",
    [string]$Theme = "BR",
    [int]$Seed = 20261208,
    [double]$FactorDuration = 0.8,
    [int]$TotalStarterSnipers = 240,
    [int]$SimSpeed = 16,
    [int]$MaxMinutes = 55,
    [int]$BootTimeoutSec = 70,
    [int]$LoadTimeoutSec = 140,
    [switch]$CreatePresetIfMissing = $true,
    [string]$Chaos = "",
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
$RepoRoot = Resolve-TabRepoRoot
$exePath = Join-Path $GameDir "TheyAreBillions.exe"
if (-not (Test-Path $exePath)) { throw "Game exe not found: $exePath" }

if ([string]::IsNullOrWhiteSpace($SaveName)) {
    $SaveName = switch ($Mode) {
        "archon2p" { "coop_sniper_archon2p" }
        "mf2p" { "coop_sniper_mf2p" }
        "mf3p" { "coop_sniper_mf3p" }
    }
}

$PeerCount = if ($Mode -eq "mf3p") { 3 } else { 2 }
$IsMultiFaction = ($Mode -ne "archon2p")
$Ports = if ($PeerCount -eq 3) { @(27901, 27902, 27903) } else { @(27901, 27902) }

$SavesDir = Join-Path $env:USERPROFILE "Documents\My Games\They Are Billions\Saves"
$BackupDir = "D:\TAB_Saves_Backup"
New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null

$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$shotDir = Join-Path $RepoRoot "reports\full_match_${Mode}_shots"
$reportPath = Join-Path $RepoRoot "reports\full_match_${Mode}_${stamp}.md"
New-Item -ItemType Directory -Force -Path $shotDir | Out-Null
Get-ChildItem $shotDir -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

function Restore-PresetSaveIfAvailable {
    param([string]$Name)
    $bakSav = Join-Path $BackupDir ($Name + ".zxsav")
    $bakChk = Join-Path $BackupDir ($Name + ".zxcheck")
    if ((Test-Path $bakSav) -and (Test-Path $bakChk)) {
        Copy-Item $bakSav -Destination (Join-Path $SavesDir ($Name + ".zxsav")) -Force
        Copy-Item $bakChk -Destination (Join-Path $SavesDir ($Name + ".zxcheck")) -Force
        return $true
    }
    return $false
}

function Backup-PresetSave {
    param([string]$Name)
    foreach ($ext in @(".zxsav", ".zxcheck")) {
        $src = Join-Path $SavesDir ($Name + $ext)
        if (-not (Test-Path $src)) { throw "Expected generated save missing: $src" }
        Copy-Item $src -Destination (Join-Path $BackupDir ($Name + $ext)) -Force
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
        $req = @{ tool = $Cmd; args = $Params } | ConvertTo-Json -Depth 10 -Compress
        $writer.WriteLine($req)
        $line = $reader.ReadLine()
        if ([string]::IsNullOrWhiteSpace($line)) { throw "Empty response for '$Cmd' on port $Port" }
        $resp = $line | ConvertFrom-Json
        if (-not $resp.ok) { throw "Tool '$Cmd' failed on port ${Port}: $($resp.error)" }
        return $resp.result
    }
    finally {
        $client.Close()
    }
}

function Try-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$Params = @{}, [int]$TimeoutMs = 15000)
    try { return Invoke-Control -Port $Port -Cmd $Cmd -Params $Params -TimeoutMs $TimeoutMs }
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
    throw "Timeout (${TimeoutSec}s) waiting for: $Description"
}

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

$script:lastMayorDispatchMsByPort = @{ 27901 = [System.Diagnostics.Stopwatch]::StartNew(); 27902 = [System.Diagnostics.Stopwatch]::StartNew(); 27903 = [System.Diagnostics.Stopwatch]::StartNew() }
$script:mayorDispatchArmedByPort = @{ 27901 = $false; 27902 = $false; 27903 = $false }
$script:pickedMayorsByPort = @{
    27901 = (New-Object 'System.Collections.Generic.HashSet[string]')
    27902 = (New-Object 'System.Collections.Generic.HashSet[string]')
    27903 = (New-Object 'System.Collections.Generic.HashSet[string]')
}
$script:mayorsPicked = 0
$script:inMainPhase = $false
function Resolve-AnyMayorIfPaused {
    foreach ($p in $Ports) {
        if ((-not $IsMultiFaction) -and ($p -ne 27901)) { continue }
        $st = Try-Control $p "game_state" @{} 4000
        if ($st -and $st.paused -and (-not $st.pausedBySession) -and (-not $st.levelEnded)) {
            if ($script:mayorDispatchArmedByPort[$p] -and $script:lastMayorDispatchMsByPort[$p].ElapsedMilliseconds -lt 2000) {
                continue
            }
            $tier = [Math]::Max(1, [Math]::Min(4, [int]$st.mayorCount + 1))
            $pickedSet = $script:pickedMayorsByPort[$p]
            $mayors = @((Try-Control $p "list_mayors" @{ level = $tier } 4000).mayors | Where-Object { $_.active -and $_.id -ne "CoopMayor_ZeroTransferFee" -and (-not $pickedSet.Contains([string]$_.id)) })
            if (-not $mayors -or $mayors.Count -eq 0) {
                $mayors = @((Try-Control $p "list_mayors" @{ level = 0 } 4000).mayors | Where-Object { $_.active -and $_.id -ne "CoopMayor_ZeroTransferFee" -and (-not $pickedSet.Contains([string]$_.id)) })
            }
            if ($mayors -and $mayors.Count -gt 0) {
                $pick = [string]$mayors[0].id
                $dayNow = [int]$st.colonyDay
                $mRes = Try-Control $p "mayor_select" @{ mayorId = $pick } 5000
                if ($mRes -and $mRes.dispatched) {
                    $null = $pickedSet.Add($pick)
                    $script:mayorsPicked++
                    $script:mayorDispatchArmedByPort[$p] = $true
                    $script:lastMayorDispatchMsByPort[$p].Restart()
                    Write-Host ("      [Mayor #{0} P{1}] Day {2} Tick {3}: selecting tier-{4} '{5}'" -f $script:mayorsPicked, ($p - 27900), $dayNow, $st.tick, $tier, $pick)
                }
                Start-Sleep -Milliseconds 350
                if ($script:inMainPhase) {
                    Try-Control 27901 "set_game_speed" @{ speed = $SimSpeed } 4000 | Out-Null
                }
            }
        }
    }
}

function Place-Cluster {
    param(
        [int]$Port,
        [string]$BuildingType,
        [ulong]$BuilderId,
        [array]$Anchors,
        [int]$MaxRadius = 10,
        [int]$MaxCount = 999,
        [int]$MinWood = 0,
        [int]$MinFood = 0,
        [int]$IdealFood = 0,
        [bool]$TowardWood = $false,
        [bool]$Force = $true,
        [int]$WaitAfterEachMs = 150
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
            $gsBefore = Try-Control $Port "game_state" @{}
            $tickBefore = if ($gsBefore -and $null -ne $gsBefore.tick) { [int]$gsBefore.tick } else { 0 }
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
                $swWait = [System.Diagnostics.Stopwatch]::StartNew()
                while ($swWait.ElapsedMilliseconds -lt 900) {
                    Start-Sleep -Milliseconds 80
                    $gsNow = Try-Control $Port "game_state" @{}
                    if ($gsNow -and [int]$gsNow.tick -ge ($tickBefore + 3)) { break }
                    if ($gsNow -and $gsNow.paused -and (-not $gsNow.pausedBySession)) {
                        Resolve-AnyMayorIfPaused
                    }
                }
                if ($WaitAfterEachMs -gt 80) {
                    $extra = $WaitAfterEachMs - [int]$swWait.ElapsedMilliseconds
                    if ($extra -gt 0) { Start-Sleep -Milliseconds $extra }
                }
            }
        }
    }
    return $placed
}

function New-Anchors {
    param([int]$Cx, [int]$Cy, [int[]]$FlatXY)
    $list = New-Object 'System.Collections.Generic.List[object]'
    for ($k = 0; $k + 1 -lt $FlatXY.Length; $k += 2) {
        $ax = $Cx + $FlatXY[$k]
        $ay = $Cy + $FlatXY[$k + 1]
        $list.Add(@($ax, $ay))
    }
    return ,$list.ToArray()
}

function Deploy-BackupBaseSkeleton {
    param(
        [int]$OwnerPid,
        [int]$Port,
        [ulong]$CcId,
        [int]$Cx,
        [int]$Cy
    )
    # 1. Expand Tesla grid evenly around CC and place WareHouses FIRST so initial stockpile storage stays large
    $tAnchors = New-Anchors $Cx $Cy @(
        0,-9, 9,0, 0,9, -9,0, 8,-8, 8,8, -8,8, -8,-8,
        0,-17, 17,0, 0,17, -17,0, 14,-14, 14,14, -14,14, -14,-14,
        0,-25, 25,0, 0,25, -25,0
    )
    $nTesla = Place-Cluster -Port $Port -BuildingType "ZX.Entities.EnergyWoodTower" -BuilderId $CcId -Anchors $tAnchors -MaxRadius 10 -MaxCount 16 -WaitAfterEachMs 100
    $nWh = Place-Cluster -Port $Port -BuildingType "ZX.Entities.WareHouse" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(10,4, -10,-4, 4,-10, -4,10)) -MaxRadius 14 -MaxCount 4 -WaitAfterEachMs 100

    # 2. PowerPlants + ShockingTowers + Executors + WallStone bastions
    $ppAnchors = New-Anchors $Cx $Cy @(16,-6, 16,8, -16,-8, -16,8, 8,-16, -8,16, 20,0, -20,0, 22,10, -22,-10)
    $nPp = Place-Cluster -Port $Port -BuildingType "ZX.Entities.PowerPlant" -BuilderId $CcId -Anchors $ppAnchors -MaxRadius 16 -MaxCount 10 -WaitAfterEachMs 100

    $defAnchors = New-Anchors $Cx $Cy @(0,-21, 21,0, 0,21, -21,0, 16,-16, 16,16, -16,16, -16,-16)
    $nShock = Place-Cluster -Port $Port -BuildingType "ZX.Entities.ShockingTower" -BuilderId $CcId -Anchors $defAnchors -MaxRadius 10 -MaxCount 8 -WaitAfterEachMs 90
    $nExec = Place-Cluster -Port $Port -BuildingType "ZX.Entities.Executor" -BuilderId $CcId -Anchors $defAnchors -MaxRadius 10 -MaxCount 8 -WaitAfterEachMs 90

    $wallFlat = New-Object 'System.Collections.Generic.List[int]'
    foreach ($d in @(-10, -8, -6, -4, -2, 0, 2, 4, 6, 8, 10)) {
        $wallFlat.Add($d); $wallFlat.Add(-24)
        $wallFlat.Add($d); $wallFlat.Add(24)
        $wallFlat.Add(-24); $wallFlat.Add($d)
        $wallFlat.Add(24); $wallFlat.Add($d)
    }
    $nWall = Place-Cluster -Port $Port -BuildingType "ZX.Entities.WallStone" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy $wallFlat.ToArray()) -MaxRadius 6 -MaxCount 44 -WaitAfterEachMs 70

    # 3. Economy & Production pool (generous farms + houses + sawmills so real place_building & train_unit always have funds)
    $farmAnchors = New-Anchors $Cx $Cy @(22,-14, 22,14, -22,-14, -22,14, 14,-22, -14,22, 14,22, -14,-22, 26,0, -26,0, 0,-26, 0,26, 28,12, -28,-12, 12,28, -12,-28)
    $nFarm = Place-Cluster -Port $Port -BuildingType "ZX.Entities.AdvancedFarm" -BuilderId $CcId -Anchors $farmAnchors -MaxRadius 28 -MaxCount 16 -MinFood 4 -IdealFood 36 -WaitAfterEachMs 100
    $nSaw = Place-Cluster -Port $Port -BuildingType "ZX.Entities.Sawmill" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(18,-18, -18,18, 18,18, -18,-18, 24,-6, -24,6, 6,24, -6,-24)) -MaxRadius 24 -MaxCount 6 -MinWood 2 -IdealWood 6 -WaitAfterEachMs 100
    $nBank = Place-Cluster -Port $Port -BuildingType "ZX.Entities.Bank" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(6,6, -6,-6, 8,-4)) -MaxRadius 14 -MaxCount 2 -WaitAfterEachMs 100
    $nMkt = Place-Cluster -Port $Port -BuildingType "ZX.Entities.Market" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(-6,6, 6,-6)) -MaxRadius 14 -MaxCount 1 -WaitAfterEachMs 100

    # Tech buildings + SoldiersCenter for real research & training queues
    $null = Place-Cluster -Port $Port -BuildingType "ZX.Entities.WoodWorkshop" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(8,-8)) -MaxRadius 14 -MaxCount 1 -WaitAfterEachMs 100
    $null = Place-Cluster -Port $Port -BuildingType "ZX.Entities.StoneWorkshop" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(-8,8)) -MaxRadius 14 -MaxCount 1 -WaitAfterEachMs 100
    $null = Place-Cluster -Port $Port -BuildingType "ZX.Entities.Foundry" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(-8,-8)) -MaxRadius 14 -MaxCount 1 -WaitAfterEachMs 100
    $nRax = Place-Cluster -Port $Port -BuildingType "ZX.Entities.SoldiersCenter" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(12,2, -12,-2)) -MaxRadius 14 -MaxCount 2 -WaitAfterEachMs 100

    # Backup StoneHouses (up to 70 so StructGold >> Starter Sniper upkeep)
    $hFlat = New-Object 'System.Collections.Generic.List[int]'
    for ($dx = -18; $dx -le 18; $dx += 3) {
        for ($dy = -18; $dy -le 18; $dy += 3) {
            if ([Math]::Abs($dx) + [Math]::Abs($dy) -ge 6) {
                $hFlat.Add($dx); $hFlat.Add($dy)
            }
        }
    }
    $nHouse = Place-Cluster -Port $Port -BuildingType "ZX.Entities.StoneHouse" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy $hFlat.ToArray()) -MaxRadius 14 -MaxCount 70 -WaitAfterEachMs 80

    # WatchTowers + Isolated far outer bait TentHouses (r=40) so roaming/waves test infection safely without chaining into base
    $nWt = Place-Cluster -Port $Port -BuildingType "ZX.Entities.WatchTowerStone" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(14,-14, -14,14, 14,14, -14,-14, 0,-16, 16,0)) -MaxRadius 10 -MaxCount 6 -WaitAfterEachMs 100
    $null = Place-Cluster -Port $Port -BuildingType "ZX.Entities.EnergyWoodTower" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(0,-34, 34,0, 0,34, -34,0)) -MaxRadius 10 -MaxCount 4 -WaitAfterEachMs 90
    $nBait = Place-Cluster -Port $Port -BuildingType "ZX.Entities.TentHouse" -BuilderId $CcId -Anchors (New-Anchors $Cx $Cy @(0,-40, 40,0, 0,40, -40,0)) -MaxRadius 10 -MaxCount 4 -WaitAfterEachMs 90

    Write-Host ("      [Setup P{0}] @({1},{2}) Tesla={3} PP={4} Shock={5} Exec={6} Wall={7} Farm={8} WH={9} Rax={10} House={11} WT={12} Bait={13}" -f `
        $OwnerPid, $Cx, $Cy, $nTesla, $nPp, $nShock, $nExec, $nWall, $nFarm, $nWh, $nRax, $nHouse, $nWt, $nBait)
}

function Convert-TickToApproxDayStr {
    param([int]$Tick, [array]$Samples)
    if ($Samples.Count -ge 2) {
        $best = $null
        foreach ($s in $Samples) {
            if ($s.tick -le $Tick) { $best = $s } else { break }
        }
        if ($null -eq $best) { $best = $Samples[0] }
        $dt = $Tick - $best.tick
        $estMs = [Math]::Max(0.0, [double]$best.ms + ($dt * 33.333336))
        $d = [int][Math]::Floor($estMs / 60000.0)
        $h = [int][Math]::Floor(($estMs % 60000.0) * 24.0 / 60000.0)
        return ("D{0:D2} {1:D2}h" -f $d, $h)
    }
    $d = [int][Math]::Floor([double]$Tick / 1800.0)
    $h = [int][Math]::Floor((([double]$Tick % 1800.0) * 24.0) / 1800.0)
    return ("~D{0:D2} {1:D2}h" -f $d, $h)
}

$hasPreset = Restore-PresetSaveIfAvailable -Name $SaveName
if (-not $hasPreset -and -not $CreatePresetIfMissing) {
    throw "Preset save '$SaveName' not found in $BackupDir and -CreatePresetIfMissing is false."
}

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 700

$RoleNames = switch ($PeerCount) {
    2 { @("full_${Mode}_host", "full_${Mode}_client") }
    3 { @("full_${Mode}_host", "full_${Mode}_client2", "full_${Mode}_client3") }
}
$LogFiles = @()
for ($i = 0; $i -lt $PeerCount; $i++) {
    $lf = Join-Path $GameDir ("TABCoopMod." + $RoleNames[$i] + ".log")
    Remove-Item $lf -Force -ErrorAction SilentlyContinue
    $LogFiles += $lf
}

$procs = @()
$tickSamples = New-Object 'System.Collections.Generic.List[object]'
$injectedStats = @{
    unitCmds = 0; buildReal = 0; buildForce = 0; cancelUndo = 0; destroy = 0;
    repair = 0; train = 0; cancelQueue = 0; garrison = 0; ungarrison = 0;
    speedChanges = 0; pauses = 0; tech = 0; mfTransfer = 0; mfWonder = 0; mayors = 0
}
$matchMeta = @{
    mode = $Mode; save = $SaveName; survivalDaysToWin = 0; startTick = 0; endTick = 0;
    endDay = 0; endHour = 0; levelEnded = $false; endStatus = -1; aliveCCs = 0;
    wallDurationSec = 0; avgTps = 0; stopReason = ""
}
$protectedIds = New-Object 'System.Collections.Generic.HashSet[uint64]'
$stressPropIds = New-Object 'System.Collections.Generic.List[hashtable]'

try {
    Write-Host ("[1/5] Launching {0} peers ({1}) for NATURAL full-match stress & drift audit..." -f $PeerCount, $Mode)
    for ($i = 0; $i -lt $PeerCount; $i++) {
        $procs += (Start-Peer -Role $RoleNames[$i] -Port $Ports[$i])
        Start-Sleep -Milliseconds 1100
    }

    Wait-Until -TimeoutSec $BootTimeoutSec -Description "All $PeerCount peers mainMenuReady" -Condition {
        foreach ($p in $Ports) {
            $s = Try-Control $p "lobby_state"
            if (-not $s -or -not $s.mainMenuReady) { return $false }
        }
        return $true
    } | Out-Null

    # Create / load preset if missing (for MF2P / MF3P first-time creation)
    if (-not $hasPreset) {
        Write-Host ("[1b/5] Preset '{0}' not in backup; generating & saving clean {1} survival save ({2}d, seed={3})..." -f $SaveName, $Mode, [int][Math]::Round($FactorDuration * 100), $Seed)
        $genRes = Invoke-Control 27901 "start_survival_gen" @{
            theme = $Theme
            seed = $Seed
            mode = $Mode
            spawnMode = $SpawnMode
            factorPop = 1.0
            factorDuration = $FactorDuration
        }
        if (-not $genRes.ok) { throw "start_survival_gen failed" }
        Wait-Until -TimeoutSec 110 -IntervalMs 350 -Description "Survival generation complete" -Condition {
            $st = Try-Control 27901 "lobby_state"
            if ($st -and -not $st.survivalGenBusy) {
                if (-not $st.survivalGenOk) { throw "Survival gen error: $($st.survivalGenError)" }
                return ($st.inLevel -and -not $st.loading)
            }
            return $false
        } | Out-Null
        Start-Sleep -Milliseconds 600

        $perPlayerSnipers = [int][Math]::Floor($TotalStarterSnipers / $PeerCount)
        for ($plId = 1; $plId -le $PeerCount; $plId++) {
            Invoke-Control 27901 "test_grant_resources" @{
                playerId = $plId; gold = 30000; wood = 500; stone = 400; iron = 300; oil = 200
                extraStorage = 1000; extraWorkers = 200; extraFood = 200; extraEnergy = 200
            } | Out-Null
            Invoke-Control 27901 "test_spawn_units" @{
                playerId = $plId; unitType = "ZX.Entities.Sniper"; count = $perPlayerSnipers; minRadius = 5; maxRadius = 20
            } | Out-Null
            Start-Sleep -Milliseconds 250
        }
        Start-Sleep -Milliseconds 600
        $saveRes = Invoke-Control 27901 "save_game" @{ name = $SaveName }
        if (-not $saveRes.ok) { throw "save_game failed for $SaveName" }
        Backup-PresetSave -Name $SaveName
        Write-Host ("      Saved & backed up preset '{0}' ({1} bytes), rebooting Host to clean lobby..." -f $SaveName, $saveRes.sizeBytes)

        # Clean reboot into fresh lobby so Host+Clients enter identically from start via normal load_save
        Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
        Start-Sleep -Milliseconds 700
        for ($i = 0; $i -lt $PeerCount; $i++) { Remove-Item $LogFiles[$i] -Force -ErrorAction SilentlyContinue }
        $procs = @()
        for ($i = 0; $i -lt $PeerCount; $i++) {
            $procs += (Start-Peer -Role $RoleNames[$i] -Port $Ports[$i])
            Start-Sleep -Milliseconds 1100
        }
        Wait-Until -TimeoutSec $BootTimeoutSec -Description "All peers rebooted mainMenuReady" -Condition {
            foreach ($p in $Ports) {
                $s = Try-Control $p "lobby_state"
                if (-not $s -or -not $s.mainMenuReady) { return $false }
            }
            return $true
        } | Out-Null
    }

    Invoke-Control 27901 "open_lobby" | Out-Null
    Invoke-Control 27901 "lobby_action" @{ action = "host_loopback" } | Out-Null
    $desiredModeStr = if ($IsMultiFaction) { "MultiFaction" } else { "Archon" }
    if ((Invoke-Control 27901 "lobby_state").coopGameMode -ne $desiredModeStr) {
        Invoke-Control 27901 "lobby_action" @{ action = "toggle_game_mode" } | Out-Null
    }

    for ($i = 1; $i -lt $PeerCount; $i++) {
        Invoke-Control $Ports[$i] "open_lobby" | Out-Null
        Invoke-Control $Ports[$i] "lobby_action" @{ action = "join_loopback" } | Out-Null
    }
    Wait-Until -TimeoutSec 25 -Description "All $PeerCount peers in $desiredModeStr lobby" -Condition {
        foreach ($p in $Ports) {
            $s = Try-Control $p "lobby_state"
            if (-not $s -or $s.peers.Count -ne $PeerCount) { return $false }
        }
        return ((Try-Control 27901 "lobby_state").coopGameMode -eq $desiredModeStr)
    } | Out-Null

    for ($i = 1; $i -lt $PeerCount; $i++) {
        Invoke-Control $Ports[$i] "lobby_action" @{ action = "toggle_ready" } | Out-Null
    }
    Wait-Until -TimeoutSec 12 -Description "Host canStart" -Condition { (Invoke-Control 27901 "lobby_state").canStart } | Out-Null

    Write-Host ("[2/5] Loading preset '{0}' across all {1} peers..." -f $SaveName, $PeerCount)
    Invoke-Control 27901 "lobby_action" @{ action = "load_save"; save = $SaveName } | Out-Null
    Wait-Until -TimeoutSec $LoadTimeoutSec -IntervalMs 500 -Description "All peers in synced level" -Condition {
        foreach ($p in $Ports) {
            $s = Try-Control $p "lobby_state"
            if (-not $s -or -not $s.inLevel -or $s.loading) { return $false }
        }
        return $true
    } | Out-Null
    Start-Sleep -Milliseconds 1200

    Invoke-Control 27901 "set_resume_countdown" @{ enabled = $false } | Out-Null
    Start-Sleep -Milliseconds 250
    $stInit = Invoke-Control 27901 "game_state"
    if ($stInit.pausedBySession -or $stInit.paused) {
        Invoke-Control 27901 "request_pause" @{ paused = $false } | Out-Null
    }
    Wait-Until -TimeoutSec 15 -Description "All peers unpaused" -Condition {
        foreach ($p in $Ports) {
            $g = Try-Control $p "game_state"
            if (-not $g -or $g.pausedBySession) { return $false }
        }
        return $true
    } | Out-Null

    $matchMeta.survivalDaysToWin = [int]$stInit.survivalDaysToWin
    $matchMeta.startTick = [int]$stInit.tick
    $tickSamples.Add(@{ tick = [int]$stInit.tick; ms = [int]$stInit.gameTimeMs })

    # Print natural wave schedule (map_layout_probe) without triggering any event
    $probe = Try-Control 27901 "map_layout_probe" @{}
    if ($probe -and $probe.levelEvents) {
        Write-Host ("      Natural Survival Duration: {0} Days | LevelEvents Schedule:" -f $matchMeta.survivalDaysToWin)
        foreach ($ev in $probe.levelEvents) {
            if ($ev.attackCC -or $ev.isFinalSwarm) {
                $evDay = [int][Math]::Floor([double]$ev.startTimeH / 24.0)
                Write-Host ("        - Day {0:D2} ({1}h): Final={2} AttackCC={3} Gens='{4}'" -f $evDay, $ev.startTimeH, $ev.isFinalSwarm, $ev.attackCC, $ev.generators)
            }
        }
    }

    # Brief outward clear (~300 ticks @ 4x) BEFORE first 8h salary tick so initial WareHouses preserve Gold stockpile!
    Write-Host "[3/5] Phase 1: Initial outward Chase clear (300 ticks @ 4x) & deploying backup build/defense skeleton..."
    Invoke-Control 27901 "set_game_speed" @{ speed = 4 } | Out-Null
    $ccEntities = @((Invoke-Control 27901 "list_entities" @{ typeContains = "CommandCenter"; onlyPlayer = $true }).entities | Sort-Object owner, id)
    if ($ccEntities.Count -lt 1) { throw "CommandCenter missing" }

    $allSnipers0 = @((Invoke-Control 27901 "list_entities" @{ typeContains = "Sniper"; onlyPlayer = $true; limit = 600 }).entities)
    $mapMaxCoord = if ($probe -and $probe.nCells) { [int]$probe.nCells - 12 } else { 244 }
    $ccByOwner = @{}
    foreach ($cc in $ccEntities) {
        $own = if ($IsMultiFaction) { [int]$cc.owner } else { 1 }
        if (-not $ccByOwner.ContainsKey($own)) { $ccByOwner[$own] = $cc }
        $null = $protectedIds.Add([uint64]$cc.id)
    }

    # Spread starter Snipers radially outward per faction
    foreach ($kv in $ccByOwner.GetEnumerator()) {
        $own = [int]$kv.Key
        $cc = $kv.Value
        $portUse = if ($IsMultiFaction) { $Ports[[Math]::Min($Ports.Count - 1, $own - 1)] } else { 27901 }
        $ownSnipers = if ($IsMultiFaction) { @($allSnipers0 | Where-Object { $_.owner -eq $own }) } else { $allSnipers0 }
        if ($ownSnipers.Count -gt 0) {
            $qSz = [int][Math]::Max(1, [Math]::Floor($ownSnipers.Count / 4))
            $dirs = @(@(0, -32), @(32, 0), @(0, 32), @(-32, 0))
            for ($q = 0; $q -lt 4; $q++) {
                $s0 = $q * $qSz
                $s1 = if ($q -eq 3) { $ownSnipers.Count - 1 } else { [Math]::Min($ownSnipers.Count - 1, ($q + 1) * $qSz - 1) }
                if ($s0 -le $s1) {
                    $ids = @($ownSnipers[$s0..$s1] | ForEach-Object { [uint64]$_.id })
                    $tx = [Math]::Max(12, [Math]::Min($mapMaxCoord, [int]$cc.x + $dirs[$q][0]))
                    $ty = [Math]::Max(12, [Math]::Min($mapMaxCoord, [int]$cc.y + $dirs[$q][1]))
                    $pUse = if (-not $IsMultiFaction -and ($q % 2) -eq 1) { 27902 } else { $portUse }
                    Try-Control $pUse "issue_command" @{ type = 2; commandName = "ZX.Commands.Attack"; ids = $ids; x = $tx; y = $ty } | Out-Null
                    $injectedStats.unitCmds++
                }
            }
            $halfS = [int][Math]::Floor($ownSnipers.Count / 2)
            Try-Control $portUse "issue_command" @{ type = 1; commandName = "ZX.Commands.Chase"; ids = @($ownSnipers[0..($halfS - 1)] | ForEach-Object { [uint64]$_.id }) } | Out-Null
            if ($IsMultiFaction) {
                Try-Control $portUse "issue_command" @{ type = 1; commandName = "ZX.Commands.Chase"; ids = @($ownSnipers[$halfS..($ownSnipers.Count - 1)] | ForEach-Object { [uint64]$_.id }) } | Out-Null
            } else {
                Try-Control 27902 "issue_command" @{ type = 1; commandName = "ZX.Commands.Chase"; ids = @($ownSnipers[$halfS..($ownSnipers.Count - 1)] | ForEach-Object { [uint64]$_.id }) } | Out-Null
            }
            $injectedStats.unitCmds += 2
        }
    }

    $clearStart = [int](Invoke-Control 27901 "game_state").tick
    $swClear = [System.Diagnostics.Stopwatch]::StartNew()
    while ($swClear.Elapsed.TotalSeconds -lt 25) {
        Resolve-AnyMayorIfPaused
        $gsC = Try-Control 27901 "game_state" @{}
        if ($gsC -and [int]$gsC.tick -ge ($clearStart + 300)) { break }
        Start-Sleep -Milliseconds 400
    }

    # Recall Snipers around CCs & deploy backup economy + defense skeletons
    foreach ($kv in $ccByOwner.GetEnumerator()) {
        $own = [int]$kv.Key
        $cc = $kv.Value
        $portUse = if ($IsMultiFaction) { $Ports[[Math]::Min($Ports.Count - 1, $own - 1)] } else { 27901 }
        $ownSnipers = if ($IsMultiFaction) {
            @((Invoke-Control 27901 "list_entities" @{ typeContains = "Sniper"; onlyPlayer = $true; limit = 600 }).entities | Where-Object { $_.owner -eq $own })
        } else {
            @((Invoke-Control 27901 "list_entities" @{ typeContains = "Sniper"; onlyPlayer = $true; limit = 600 }).entities)
        }
        if ($ownSnipers.Count -gt 0) {
            $ids = @($ownSnipers | ForEach-Object { [uint64]$_.id })
            Try-Control $portUse "issue_command" @{ type = 2; commandName = "ZX.Commands.Attack"; ids = $ids; x = [double]$cc.x; y = [double]$cc.y } | Out-Null
            $injectedStats.unitCmds++
        }
        Deploy-BackupBaseSkeleton -OwnerPid $own -Port $portUse -CcId ([uint64]$cc.id) -Cx ([int]$cc.x) -Cy ([int]$cc.y)
    }

    # Garrison WatchTowerStones & protect all initial core buildings from self-demolition
    foreach ($e in @((Invoke-Control 27901 "list_entities" @{ onlyPlayer = $true; limit = 2000 }).entities)) {
        $null = $protectedIds.Add([uint64]$e.id)
    }
    foreach ($kv in $ccByOwner.GetEnumerator()) {
        $own = [int]$kv.Key
        $cc = $kv.Value
        $portUse = if ($IsMultiFaction) { $Ports[[Math]::Min($Ports.Count - 1, $own - 1)] } else { 27901 }
        $wts = @((Try-Control $portUse "list_entities" @{ typeContains = "WatchTowerStone"; onlyPlayer = $true; limit = 40 }).entities | Where-Object { (-not $IsMultiFaction) -or ($_.owner -eq $own) })
        if ($wts.Count -gt 0) {
            Try-Control $portUse "tower_garrison" @{
                onePerEmpty = $false; radius = 65; x = [double]$cc.x; y = [double]$cc.y
                towerIds = @($wts | ForEach-Object { [uint64]$_.id })
            } | Out-Null
            $injectedStats.garrison++
        }
    }

    Start-Sleep -Milliseconds 600
    Resolve-AnyMayorIfPaused
    Invoke-Control 27901 "capture_panorama" @{ path = (Join-Path $shotDir "01_setup_day0.jpg"); resolution = 2048; reveal = $true } | Out-Null

    # Phase 2: NATURAL FULL MATCH WITH DENSE CONTINUOUS COMMAND INJECTION
    $script:inMainPhase = $true
    Write-Host ("[4/5] Running NATURAL full match (TargetSpeed={0}x, MaxMinutes={1}) — NO fake wave triggers! Injecting heavy commands..." -f $SimSpeed, $MaxMinutes)
    Invoke-Control 27901 "set_game_speed" @{ speed = $SimSpeed } | Out-Null

    $swMatch = [System.Diagnostics.Stopwatch]::StartNew()
    $lastLogSw = [System.Diagnostics.Stopwatch]::StartNew()
    $round = 0
    $lastReportedDay = -1
    $midShotTaken = $false
    $lateShotTaken = $false
    $prevTick = [int](Invoke-Control 27901 "game_state").tick
    $prevTime = 0.0
    $techList = @("ZX.Commands.TechMarket", "ZX.Commands.TechStoneWorkshop", "ZX.Commands.TechBank", "ZX.Commands.TechFoundry", "ZX.Commands.TechShockingTower", "ZX.Commands.TechExecutor", "ZX.Commands.TechAdvancedFarm")
    $techCursor = 0
    $lastCmdTime = [System.Diagnostics.Stopwatch]::StartNew()

    while ($swMatch.Elapsed.TotalMinutes -lt $MaxMinutes) {
        for ($pi = 0; $pi -lt $procs.Count; $pi++) {
            if ($procs[$pi].HasExited) {
                $matchMeta.stopReason = "Peer[$pi] exited unexpectedly at t=$($prevTick)"
                throw $matchMeta.stopReason
            }
        }

        Resolve-AnyMayorIfPaused
        $gs = Try-Control 27901 "game_state" @{} 8000
        if (-not $gs) {
            Start-Sleep -Milliseconds 500
            continue
        }

        $curTick = [int]$gs.tick
        $curDay = [int]$gs.colonyDay
        $curHr = [int]$gs.colonyHour
        $tickSamples.Add(@{ tick = $curTick; ms = [int]$gs.gameTimeMs })

        if ((-not $gs.paused) -and (-not $gs.pausedBySession) -and ([double]$gs.gameSpeed -gt 0.05) -and ([double]$gs.gameSpeed -lt ($SimSpeed - 0.5))) {
            Try-Control 27901 "set_game_speed" @{ speed = $SimSpeed } 4000 | Out-Null
        }

        if ($gs.levelEnded) {
            $matchMeta.stopReason = "Natural levelEnded=true (endStatus=$($gs.endStatus))"
            Write-Host ("      >>> MATCH ENDED NATURALLY at Day {0} {1:D2}h (Tick {2}, endStatus={3}, AliveCC={4})!" -f $curDay, $curHr, $curTick, $gs.endStatus, $gs.aliveCommandCenters)
            break
        }

        # Progress print every Day change OR every 25 real seconds
        if ($curDay -ne $lastReportedDay -or $lastLogSw.Elapsed.TotalSeconds -ge 25) {
            $elapsedWall = $swMatch.Elapsed.TotalSeconds
            $dtWall = [Math]::Max(0.2, $elapsedWall - $prevTime)
            $instTps = [Math]::Round(($curTick - $prevTick) / $dtWall, 1)
            $prevTick = $curTick
            $prevTime = $elapsedWall
            $lastReportedDay = $curDay
            $lastLogSw.Restart()

            $mNow = Try-Control 27901 "map_metrics" @{} 8000
            $zCnt = if ($mNow) { $mNow.zombiesTotal } else { "?" }
            $dCnt = if ($mNow) { $mNow.doomVillages } else { "?" }
            $resyncSoFar = @(Select-String -Path $LogFiles[0] -Pattern "Auto-resync triggered" -ErrorAction SilentlyContinue).Count
            $driftSoFar = @(Select-String -Path $LogFiles[0] -Pattern "HARD DESYNC|MISMATCH|SOFT POS DRIFT|SOFT AGGRO|TRANSIENT STATE DRIFT|TRANSIENT PROJ" -ErrorAction SilentlyContinue).Count

            Write-Host ("      [Day {0:D2}/{1} {2:D2}h | t={3} | {4} TPS ({5}x) | Wall={6:F1}m] Zombies={7} Doom={8} AliveCC={9} | Drifts={10} Resyncs={11} Cmds={12}" -f `
                $curDay, $matchMeta.survivalDaysToWin, $curHr, $curTick, $instTps, $gs.gameSpeed, ($elapsedWall / 60.0), $zCnt, $dCnt, $gs.aliveCommandCenters, $driftSoFar, $resyncSoFar, ($injectedStats.unitCmds + $injectedStats.buildReal + $injectedStats.buildForce + $injectedStats.cancelUndo + $injectedStats.destroy + $injectedStats.train))

            if (-not $midShotTaken -and $matchMeta.survivalDaysToWin -gt 0 -and $curDay -ge [int]($matchMeta.survivalDaysToWin * 0.35)) {
                $midShotTaken = $true
                Try-Control 27901 "capture_panorama" @{ path = (Join-Path $shotDir "02_mid_game.jpg"); resolution = 2048; reveal = $true } | Out-Null
            }
            if (-not $lateShotTaken -and $matchMeta.survivalDaysToWin -gt 0 -and $curDay -ge [int]($matchMeta.survivalDaysToWin * 0.80)) {
                $lateShotTaken = $true
                Try-Control 27901 "capture_panorama" @{ path = (Join-Path $shotDir "03_late_waves.jpg"); resolution = 2048; reveal = $true } | Out-Null
            }
        }

        # Continuous heavy command injection loop (~once per 1.2s real time)
        if ($lastCmdTime.ElapsedMilliseconds -ge 1200) {
            $lastCmdTime.Restart()
            $round++

            $peerIdx = $round % $PeerCount
            $actPort = $Ports[$peerIdx]
            $actOwner = if ($IsMultiFaction) { $peerIdx + 1 } else { 1 }
            $actCc = $ccByOwner[$actOwner]
            if (-not $actCc) { $actCc = $ccEntities[0] }
            $cx = [int]$actCc.x
            $cy = [int]$actCc.y

            # A. Build stress structure in safe inner build ring (non-infectable types only so houses don't chain-infect CC)
            $stressType = switch ($round % 3) {
                0 { "ZX.Entities.WallWood" }
                1 { "ZX.Entities.WatchTowerWood" }
                2 { "ZX.Entities.EnergyWoodTower" }
            }
            $probeX = [Math]::Max(12, [Math]::Min($mapMaxCoord, $cx + (($round % 2 -eq 0) ? 14 : -14) + (($round * 7) % 7 - 3)))
            $probeY = [Math]::Max(12, [Math]::Min($mapMaxCoord, $cy + (($round % 3 -eq 0) ? -14 : 14) + (($round * 5) % 7 - 3)))
            $spot = Try-Control $actPort "find_build_spot" @{
                buildingType = $stressType; cx = $probeX; cy = $probeY; sizeW = 2; sizeH = 2; maxRadius = 16
            } 5000
            if ($spot -and $spot.found) {
                $useForce = (($round % 7) -eq 0)
                $bTool = if ($useForce) { "force_place_building" } else { "place_building" }
                $pb = Try-Control $actPort $bTool @{
                    buildingType = $stressType; builderId = [uint64]$actCc.id; x = $spot.x; y = $spot.y; sizeW = [int]$spot.sizeW; sizeH = [int]$spot.sizeH
                } 5000
                if ($pb -and $pb.dispatched) {
                    if ($useForce) { $injectedStats.buildForce++ } else { $injectedStats.buildReal++ }
                }
            }

            # Discover and cancel/demolish unprotected stress buildings (never touching protected core structures)
            $tearType = switch ($round % 3) {
                0 { "WallWood" }
                1 { "WatchTowerWood" }
                2 { "EnergyWoodTower" }
            }
            $candList = @((Try-Control $actPort "list_entities" @{ typeContains = $tearType; onlyPlayer = $true; nearX = $cx; nearY = $cy; limit = 24 } 4000).entities)
            $tearCands = @($candList | Where-Object {
                $id = [uint64]$_.id
                (-not $protectedIds.Contains($id)) -and ((-not $IsMultiFaction) -or ($_.owner -eq $actOwner))
            })
            if ($tearCands.Count -gt 2) {
                $victim = $tearCands[$round % $tearCands.Count]
                $dPort = $Ports[($round + 1) % $PeerCount]
                $dCmd = if (($round % 2) -eq 0) { "ZX.Commands.UndoBuilding" } else { "ZX.Commands.Destroy" }
                $dm = Try-Control $dPort "issue_command" @{ type = 1; commandName = $dCmd; ids = @([uint64]$victim.id) } 4000
                if ($dm -and $dm.dispatched) {
                    if ($dCmd -like "*Undo*") { $injectedStats.cancelUndo++ } else { $injectedStats.destroy++ }
                }
            }

            # B. Unit Combat / Patrol / Chase / Stop / Hold micro across squads
            $unitsList = @((Try-Control $actPort "list_entities" @{ typeContains = "Sniper"; onlyPlayer = $true; limit = 160 } 4000).entities)
            if ($IsMultiFaction) { $unitsList = @($unitsList | Where-Object { $_.owner -eq $actOwner }) }
            if ($unitsList.Count -ge 4) {
                $take = [Math]::Min(18, $unitsList.Count)
                $offset = ($round * 11) % [Math]::Max(1, $unitsList.Count - $take + 1)
                $subIds = @($unitsList[$offset..($offset + $take - 1)] | ForEach-Object { [uint64]$_.id })
                $ang = ($round * 0.785398) # step 45 deg
                $rad = if (($round % 2) -eq 0) { 16.0 + (($round % 4) * 3.0) } else { 24.0 + (($round % 4) * 6.0) } # guard inner perimeter & outer approaches
                $ux = [Math]::Max(12.0, [Math]::Min([double]$mapMaxCoord, $cx + [Math]::Cos($ang) * $rad))
                $uy = [Math]::Max(12.0, [Math]::Min([double]$mapMaxCoord, $cy + [Math]::Sin($ang) * $rad))
                switch ($round % 5) {
                    0 { Try-Control $actPort "issue_command" @{ type = 2; commandName = "ZX.Commands.Attack"; ids = $subIds; x = $ux; y = $uy } 4000 | Out-Null }
                    1 { Try-Control $actPort "issue_command" @{ type = 2; commandName = "ZX.Commands.Patrol"; ids = $subIds; x = $ux; y = $uy } 4000 | Out-Null }
                    2 { Try-Control $actPort "move_units" @{ ids = $subIds; x = $ux; y = $uy } 4000 | Out-Null }
                    3 { Try-Control $actPort "issue_command" @{ type = 1; commandName = "ZX.Commands.Chase"; ids = $subIds } 4000 | Out-Null }
                    4 {
                        Try-Control $actPort "issue_command" @{ type = 1; commandName = "ZX.Commands.Hold"; ids = @($subIds[0..([Math]::Min(3, $subIds.Count - 1))]) } 4000 | Out-Null
                        Try-Control $actPort "issue_command" @{ type = 2; commandName = "ZX.Commands.Attack"; ids = $subIds; x = $ux; y = $uy; shift = $true } 4000 | Out-Null
                    }
                }
                $injectedStats.unitCmds++
            }

            # C. Train units + cancel production queue slots
            if (($round % 2) -eq 0) {
                $scList = @((Try-Control $actPort "list_entities" @{ typeContains = "SoldiersCenter"; onlyPlayer = $true; limit = 10 } 4000).entities)
                if ($IsMultiFaction) { $scList = @($scList | Where-Object { $_.owner -eq $actOwner }) }
                if ($scList -and $scList.Count -gt 0) {
                    $bid = [uint64]$scList[$round % $scList.Count].id
                    $uTrain = if (($round % 6) -eq 0) { "ZX.Entities.Sniper" } elseif (($round % 4) -eq 0) { "ZX.Entities.SoldierRegular" } else { "ZX.Entities.Ranger" }
                    Try-Control $actPort "train_unit" @{ barracksId = $bid; unitType = $uTrain } 4000 | Out-Null
                    $injectedStats.train++
                    if (($round % 14) -eq 0) {
                        Try-Control $actPort "train_unit" @{ barracksId = $bid; unitType = "ZX.Entities.Ranger" } 4000 | Out-Null
                        $injectedStats.train++
                        Start-Sleep -Milliseconds 160
                        Try-Control $actPort "cancel_queued_order" @{ ids = @($bid); slot = 0 } 4000 | Out-Null
                        $injectedStats.cancelQueue++
                    }
                }
            }

            # D. Periodic Repair perimeter + Garrison/Ungarrison WatchTowers + Tech Research
            if (($round % 5) -eq 0) {
                $wStone = @((Try-Control $actPort "list_entities" @{ typeContains = "WallStone"; onlyPlayer = $true; nearX = $cx; nearY = $cy; limit = 24 } 4000).entities | Where-Object { (-not $IsMultiFaction) -or ($_.owner -eq $actOwner) })
                if ($wStone -and $wStone.Count -gt 0) {
                    Try-Control $actPort "issue_command" @{ type = 1; commandName = "ZX.Commands.Repair"; ids = @($wStone | ForEach-Object { [uint64]$_.id }) } 4000 | Out-Null
                    $injectedStats.repair++
                }
            }
            if (($round % 12) -eq 0) {
                $wtList = @((Try-Control $actPort "list_entities" @{ typeContains = "WatchTowerStone"; onlyPlayer = $true; nearX = $cx; nearY = $cy; limit = 8 } 4000).entities | Where-Object { (-not $IsMultiFaction) -or ($_.owner -eq $actOwner) })
                if ($wtList -and $wtList.Count -gt 0) {
                    $tIds = @($wtList | ForEach-Object { [uint64]$_.id })
                    if (($round % 24) -eq 0) {
                        Try-Control $actPort "tower_ungarrison" @{ towerIds = @($tIds[0]) } 4000 | Out-Null
                        $injectedStats.ungarrison++
                    } else {
                        Try-Control $actPort "tower_garrison" @{ onePerEmpty = $false; radius = 45; x = [double]$cx; y = [double]$cy; towerIds = $tIds } 4000 | Out-Null
                        $injectedStats.garrison++
                    }
                }
            }
            if (($round % 8) -eq 0) {
                $techCmd = $techList[$techCursor % $techList.Count]
                $techCursor++
                $labs = @((Try-Control $actPort "list_entities" @{ typeContains = "Workshop"; onlyPlayer = $true; limit = 6 } 4000).entities) + @((Try-Control $actPort "list_entities" @{ typeContains = "Foundry"; onlyPlayer = $true; limit = 6 } 4000).entities)
                if ($IsMultiFaction) { $labs = @($labs | Where-Object { $_.owner -eq $actOwner }) }
                if ($labs -and $labs.Count -gt 0) {
                    Try-Control $actPort "issue_command" @{ type = 1; playerId = $actOwner; commandName = $techCmd; ids = @([uint64]$labs[0].id) } 4000 | Out-Null
                    $injectedStats.tech++
                }
            }

            # E. MultiFaction-specific ally transfer & wonder funding
            if ($IsMultiFaction -and ($round % 4) -eq 0) {
                $toPeer = ($actOwner % $PeerCount) + 1
                Try-Control $actPort "transfer_resource" @{ toPlayer = $toPeer; resource = "Gold"; amount = 50 } 4000 | Out-Null
                $injectedStats.mfTransfer++
                if (($round % 8) -eq 0) {
                    Try-Control $actPort "wonder_contribute" @{ wonder = "Telescope"; resource = "Gold"; amount = 200 } 4000 | Out-Null
                    $injectedStats.mfWonder++
                }
            }

            # F. Periodic Speed & Pause/Resume lockstep transitions
            if (($round % 22) -eq 0) {
                $spdChoice = if (($round % 44) -eq 0) { 8 } else { 12 }
                Try-Control $actPort "set_game_speed" @{ speed = $spdChoice } 4000 | Out-Null
                $injectedStats.speedChanges++
                Start-Sleep -Milliseconds 300
                Try-Control 27901 "set_game_speed" @{ speed = $SimSpeed } 4000 | Out-Null
                $injectedStats.speedChanges++
            }
            if (($round % 35) -eq 0) {
                Try-Control $actPort "set_paused" @{ paused = $true } 4000 | Out-Null
                Start-Sleep -Milliseconds 250
                Try-Control 27901 "set_paused" @{ paused = $false } 4000 | Out-Null
                $injectedStats.pauses++
            }
        }

        Start-Sleep -Milliseconds 350
    }

    if ([string]::IsNullOrEmpty($matchMeta.stopReason)) {
        $matchMeta.stopReason = "Safety MaxMinutes=$MaxMinutes elapsed"
    }

    Resolve-AnyMayorIfPaused
    Try-Control 27901 "capture_panorama" @{ path = (Join-Path $shotDir "04_end_state.jpg"); resolution = 2048; reveal = $true } 15000 | Out-Null
    $gsEnd = Try-Control 27901 "game_state" @{} 8000
    $matchMeta.wallDurationSec = [Math]::Round($swMatch.Elapsed.TotalSeconds, 1)
    if ($gsEnd) {
        $matchMeta.endTick = [int]$gsEnd.tick
        $matchMeta.endDay = [int]$gsEnd.colonyDay
        $matchMeta.endHour = [int]$gsEnd.colonyHour
        $matchMeta.levelEnded = [bool]$gsEnd.levelEnded
        $matchMeta.endStatus = [int]$gsEnd.endStatus
        $matchMeta.aliveCCs = [int]$gsEnd.aliveCommandCenters
    }
    $injectedStats.mayors = $script:mayorsPicked
    if ($matchMeta.wallDurationSec -gt 0) {
        $matchMeta.avgTps = [Math]::Round(($matchMeta.endTick - $matchMeta.startTick) / $matchMeta.wallDurationSec, 1)
    }
}
finally {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
    Restore-PresetSaveIfAvailable -Name $SaveName | Out-Null
}

# ==================== TELEMETRY & DRIFT/RELOAD ANALYZER ====================
Write-Host ""
Write-Host "==================== FULL NATURAL MATCH TELEMETRY ($Mode) ===================="
Write-Host ("Result      : Mode={0} Save={1} | Reason={2}" -f $matchMeta.mode, $matchMeta.save, $matchMeta.stopReason)
Write-Host ("Progression : StartTick={0} -> EndTick={1} (Day {2}/{3} {4:D2}h) | Wall={5}s AvgTPS={6}" -f `
    $matchMeta.startTick, $matchMeta.endTick, $matchMeta.endDay, $matchMeta.survivalDaysToWin, $matchMeta.endHour, $matchMeta.wallDurationSec, $matchMeta.avgTps)
Write-Host ("Outcome     : LevelEnded={0} EndStatus={1} AliveCC={2}" -f $matchMeta.levelEnded, $matchMeta.endStatus, $matchMeta.aliveCCs)
Write-Host ("Cmds Injected: Unit={0} RealBuild={1} ForceBuild={2} Undo={3} Destroy={4} Repair={5} Train={6} CancelQ={7} Gar={8}/{9} Tech={10} Mayor={11} Spd={12} Pause={13}" -f `
    $injectedStats.unitCmds, $injectedStats.buildReal, $injectedStats.buildForce, $injectedStats.cancelUndo, $injectedStats.destroy, $injectedStats.repair, $injectedStats.train, $injectedStats.cancelQueue, $injectedStats.garrison, $injectedStats.ungarrison, $injectedStats.tech, $injectedStats.mayors, $injectedStats.speedChanges, $injectedStats.pauses)

$md = New-Object System.Text.StringBuilder(8192)
[void]$md.AppendLine("# Full Natural Match Telemetry Report ($Mode - $SaveName)")
[void]$md.AppendLine("")
[void]$md.AppendLine("- **Timestamp**: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
[void]$md.AppendLine("- **Stop Reason**: $($matchMeta.stopReason)")
[void]$md.AppendLine("- **Match Progression**: Tick $($matchMeta['startTick']) -> $($matchMeta['endTick']) (Day $($matchMeta['endDay']) / $($matchMeta['survivalDaysToWin']) $($matchMeta['endHour'])h)")
[void]$md.AppendLine("- **Wall Duration / Avg TPS**: $($matchMeta.wallDurationSec)s ($($matchMeta.avgTps) TPS)")
[void]$md.AppendLine("- **Outcome**: levelEnded=$($matchMeta.levelEnded), endStatus=$($matchMeta.endStatus), aliveCC=$($matchMeta.aliveCCs)")
[void]$md.AppendLine("- **Commands Injected**: unit=$($injectedStats.unitCmds), realBuild=$($injectedStats.buildReal), forceBuild=$($injectedStats.buildForce), undo=$($injectedStats.cancelUndo), destroy=$($injectedStats.destroy), repair=$($injectedStats.repair), train=$($injectedStats.train), cancelQ=$($injectedStats.cancelQueue), garrison=$($injectedStats.garrison)/$($injectedStats.ungarrison), tech=$($injectedStats.tech), mayors=$($injectedStats.mayors), speed=$($injectedStats.speedChanges), pauses=$($injectedStats.pauses), mfTransfer=$($injectedStats.mfTransfer), mfWonder=$($injectedStats.mfWonder)")
[void]$md.AppendLine("")

$tickReg = [regex]'Tick(?:=|\s+)(\d+)'
$timeReg = [regex]'^\[([^\]]+)\]'

for ($i = 0; $i -lt $LogFiles.Count; $i++) {
    $role = $RoleNames[$i]
    $lp = $LogFiles[$i]
    if (-not (Test-Path $lp)) {
        Write-Host "[$role] MISSING LOG: $lp"
        continue
    }

    $lines = Get-Content -Path $lp -Encoding UTF8 -ErrorAction SilentlyContinue
    # Merge Perf tick samples from host log if available to improve Day conversion accuracy
    if ($i -eq 0) {
        $perfMatches = @($lines | Select-String -Pattern '\[Perf\] tick=(\d+)')
        # keep existing $tickSamples (exact colonyDay/ms from runtime)
    }

    $reloadEvents = New-Object 'System.Collections.Generic.List[string]'
    $driftEvents = New-Object 'System.Collections.Generic.List[string]'
    $errorEvents = New-Object 'System.Collections.Generic.List[string]'
    $cancelQErrorEvents = New-Object 'System.Collections.Generic.List[string]'

    $cntErr = 0; $cntNonCancelQErr = 0; $cntCancelQErr = 0
    $cntResync = 0; $cntHard = 0; $cntMismatch = 0; $cntTransient = 0; $cntProj = 0
    $cntSoftAggro = 0; $cntSoftPos = 0; $cntIdDrift = 0; $cntClientKill = 0; $cntAsyncAlign = 0; $cntMatch = 0

    foreach ($ln in $lines) {
        if ($ln -match '\[ERROR\]') {
            $cntErr++
            if ($ln -match 'CancelQueuedOrder') {
                $cntCancelQErr++
                if ($cancelQErrorEvents.Count -lt 20) { $cancelQErrorEvents.Add($ln) }
            }
            else {
                $cntNonCancelQErr++
                if ($errorEvents.Count -lt 50) { $errorEvents.Add($ln) }
            }
        }
        elseif ($ln -match '\[StateChecksum\].*MATCH') { $cntMatch++ }

        $tickVal = -1
        $tm = $tickReg.Match($ln)
        if ($tm.Success) { $tickVal = [int]$tm.Groups[1].Value }
        $dayBadge = if ($tickVal -ge 0) { Convert-TickToApproxDayStr -Tick $tickVal -Samples $tickSamples } else { "?" }
        $tsm = $timeReg.Match($ln)
        $tsStr = if ($tsm.Success) { $tsm.Groups[1].Value } else { "-" }

        if ($ln -match 'Auto-resync triggered|L3 Auto-resync|Exporting Host snapshot|Host starting symmetric reload|Host symmetric snapshot reload finished|Broadcasting Snapshot|Receiving Snapshot from Host|Client finished loading snapshot|SnapshotLoadedAck timeout|Manual resync') {
            if ($ln -match 'Auto-resync') { $cntResync++ }
            if ($reloadEvents.Count -lt 400) {
                $reloadEvents.Add("| $tsStr | $dayBadge | $tickVal | $ln |")
            }
        }
        if ($ln -match 'HARD DESYNC DETECTED') { $cntHard++; $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | HARD_DESYNC | $ln |") }
        elseif ($ln -match '\[StateChecksum\].*MISMATCH|DESYNC DETECTED') { $cntMismatch++; $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | MISMATCH | $ln |") }
        elseif ($ln -match 'TRANSIENT STATE DRIFT') { $cntTransient++; $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | TRANSIENT | $ln |") }
        elseif ($ln -match 'TRANSIENT PROJ DIFF') { $cntProj++; $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | PROJ_DIFF | $ln |") }
        elseif ($ln -match 'SOFT AGGRO/POS DRIFT') { $cntSoftAggro++; $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | SOFT_AGGRO | $ln |") }
        elseif ($ln -match 'SOFT POS DRIFT') { $cntSoftPos++; $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | SOFT_POS | $ln |") }
        elseif ($ln -match 'ID COUNTER DRIFT') { $cntIdDrift++; $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | ID_DRIFT | $ln |") }
        elseif ($ln -match '\[DriftOnset\]') { $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | DRIFT_ONSET | $ln |") }
        elseif ($ln -match '\[ClientZombieKill\] Executed') { $cntClientKill++; if ($driftEvents.Count -lt 500) { $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | CLIENT_KILL | $ln |") } }
        elseif ($ln -match '\[AsyncEconAlign\]|\[AsyncProdAlign\]|\[AsyncStructAlign\]') { $cntAsyncAlign++; if ($driftEvents.Count -lt 500) { $driftEvents.Add("| $tsStr | $dayBadge | $tickVal | ASYNC_ALIGN | $ln |") } }
    }

    Write-Host ("[{0}] Errors={1}(NonCancelQ={2},CancelQ={3}) MATCH={4} | Resyncs={5} Hard={6} Mismatch={7} Transient={8} Proj={9} SoftAggro={10} SoftPos={11} IdDrift={12} ClientKills={13} AsyncAlign={14}" -f `
        $role, $cntErr, $cntNonCancelQErr, $cntCancelQErr, $cntMatch, $cntResync, $cntHard, $cntMismatch, $cntTransient, $cntProj, $cntSoftAggro, $cntSoftPos, $cntIdDrift, $cntClientKill, $cntAsyncAlign)

    [void]$md.AppendLine("## Peer: $role")
    [void]$md.AppendLine("- Summary: Errors=$cntErr (NonCancelQ=$cntNonCancelQErr, CancelQ=$cntCancelQErr), MATCH=$cntMatch, Resyncs=$cntResync, HardDesync=$cntHard, Mismatch=$cntMismatch, Transient=$cntTransient, Proj=$cntProj, SoftAggro=$cntSoftAggro, SoftPos=$cntSoftPos, IdDrift=$cntIdDrift, ClientKills=$cntClientKill, AsyncAlign=$cntAsyncAlign")
    [void]$md.AppendLine("")
    [void]$md.AppendLine("### Reload & Resync Events ($($reloadEvents.Count))")
    [void]$md.AppendLine("| WallTime | GameDay | Tick | Log |")
    [void]$md.AppendLine("|---|---|---|---|")
    foreach ($re in $reloadEvents) { [void]$md.AppendLine($re) }
    [void]$md.AppendLine("")
    [void]$md.AppendLine("### Drift Events ($($driftEvents.Count))")
    [void]$md.AppendLine("| WallTime | GameDay | Tick | Category | Log |")
    [void]$md.AppendLine("|---|---|---|---|---|")
    foreach ($de in ($driftEvents | Select-Object -First 400)) { [void]$md.AppendLine($de) }
    if ($errorEvents.Count -gt 0) {
        [void]$md.AppendLine("")
        [void]$md.AppendLine("### Non-CancelQ Errors ($cntNonCancelQErr, showing $($errorEvents.Count))")
        foreach ($ee in $errorEvents) { [void]$md.AppendLine("- ``$ee``") }
    }
    if ($cancelQErrorEvents.Count -gt 0) {
        [void]$md.AppendLine("")
        [void]$md.AppendLine("### CancelQueuedOrder Stale-Queue Errors ($cntCancelQErr, showing first $($cancelQErrorEvents.Count))")
        foreach ($ce in $cancelQErrorEvents) { [void]$md.AppendLine("- ``$ce``") }
    }
    [void]$md.AppendLine("")
}

$md.ToString() | Set-Content -Path $reportPath -Encoding UTF8
Write-Host ""
Write-Host "Full telemetry report written to: $reportPath"
