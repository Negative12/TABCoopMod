param(
    [string]$GameDir = "",
    [string]$OutputDir = "",
    [int]$Resolution = 2048,
    [int]$BootTimeoutSec = 50,
    [int[]]$OnlySeeds = @(),
    [switch]$SkipVanilla
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path (Resolve-TabRepoRoot) "reports"
}

function Invoke-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$CmdArgs = @{})
    $payload = @{ id = 1; tool = $Cmd; args = $CmdArgs } | ConvertTo-Json -Compress -Depth 6
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        $client.ReceiveTimeout = 120000
        $client.SendTimeout = 10000
        $client.Connect("127.0.0.1", $Port)
        $stream = $client.GetStream()
        $writer = New-Object System.IO.StreamWriter($stream, [System.Text.Encoding]::UTF8)
        $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
        $writer.WriteLine($payload)
        $writer.Flush()
        $line = $reader.ReadLine()
        if ([string]::IsNullOrEmpty($line)) {
            throw "Empty response from control port $Port for $Cmd"
        }
        $obj = $line | ConvertFrom-Json
        if (-not $obj.ok) {
            throw "Control command '$Cmd' on port $Port failed: $($obj.error)"
        }
        return $obj.result
    }
    finally {
        $client.Close()
    }
}

function Try-Control {
    param([int]$Port, [string]$Cmd, [hashtable]$CmdArgs = @{})
    try { return Invoke-Control $Port $Cmd $CmdArgs } catch { return $null }
}

$panoSubDirName = "panoramas_900_trial10"
$panoDir = Join-Path $OutputDir $panoSubDirName
New-Item -ItemType Directory -Force -Path $panoDir | Out-Null

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

$logFile = Join-Path $GameDir "TABCoopMod.pano_900_trial10.log"
if (Test-Path $logFile) { Remove-Item $logFile -Force -ErrorAction SilentlyContinue }

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = (Join-Path $GameDir "TheyAreBillions.exe")
$psi.WorkingDirectory = $GameDir
$psi.UseShellExecute = $false
$psi.EnvironmentVariables["TABCOOP_CONTROL_PORT"] = "27903"
$psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = "0"
$psi.EnvironmentVariables["TABCOOP_ROLE"] = "pano_900_trial10"
$psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = "TABCoopMod.pano_900_trial10.log"
$psi.EnvironmentVariables.Remove("TABCOOP_TEST")

$seeds = @(900101, 900102, 900103, 900104, 900105, 900106, 900107, 900108, 900109, 900110)

$configs = @(
    @{ key = "1p_van";   label = "1P 原版基线"; mode = "vanilla"; playerCount = 1; spawnMode = "Vanilla" },
    @{ key = "mf2p_sep"; label = "2P 分离模式"; mode = "mf2p";    playerCount = 2; spawnMode = "Separated" },
    @{ key = "mf2p_cls"; label = "2P 聚集模式"; mode = "mf2p";    playerCount = 2; spawnMode = "Clustered" },
    @{ key = "mf3p_sep"; label = "3P 分离模式"; mode = "mf3p";    playerCount = 3; spawnMode = "Separated" },
    @{ key = "mf3p_cls"; label = "3P 聚集模式"; mode = "mf3p";    playerCount = 3; spawnMode = "Clustered" }
)

$jsonPath = Join-Path $OutputDir "trial10_900_panorama_metrics.json"
$existingBySeed = @{}
if (($OnlySeeds.Count -gt 0 -or $SkipVanilla) -and (Test-Path $jsonPath)) {
    $prev = Get-Content -Path $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($ps in $prev) {
        $existingBySeed[[int]$ps.requestedSeed] = $ps
    }
}

$proc = $null
$seedEntries = @()

try {
    Write-Host "[1/3] Launching game instance for 10-seed 900% VO panorama trial..."
    $proc = [System.Diagnostics.Process]::Start($psi)

    $deadline = (Get-Date).AddSeconds($BootTimeoutSec)
    while ($true) {
        if ((Get-Date) -gt $deadline) { throw "Timed out waiting for mainMenuReady" }
        $st = Try-Control 27903 "lobby_state"
        if ($st -and $st.mainMenuReady) { break }
        Start-Sleep -Milliseconds 300
    }
    Write-Host "[2/3] Main menu ready. Capturing VO 900% (Pop=1.5x, Duration=0.8x)..."

    $mapIdx = 0
    foreach ($seed in $seeds) {
        $mapIdx++
        if ($OnlySeeds.Count -gt 0 -and ($OnlySeeds -notcontains $seed) -and $existingBySeed.ContainsKey($seed)) {
            $cached = $existingBySeed[$seed]
            foreach ($ccase in $cached.cases) {
                if ($ccase.mode -eq "vanilla") {
                    $ccase.metrics.closeDoomQuotaRolled = $false
                    $ccase.metrics.closeDoomExempted = $false
                    $ccase.metrics.corridorsCarved = 0
                }
            }
            $seedEntries += $cached
            continue
        }
        $seedEntry = @{
            mapIndex = $mapIdx
            theme = "VO"
            cnName = "第 $mapIdx 张 · 酸蚀之地 900% (Seed $seed)"
            requestedSeed = $seed
            cases = @()
        }

        foreach ($cfg in $configs) {
            if ($SkipVanilla -and $cfg.mode -eq "vanilla" -and $existingBySeed.ContainsKey($seed)) {
                $cachedVan = $existingBySeed[$seed].cases | Where-Object { $_.mode -eq "vanilla" } | Select-Object -First 1
                if ($cachedVan) {
                    $cachedVan.metrics.closeDoomQuotaRolled = $false
                    $cachedVan.metrics.closeDoomExempted = $false
                    $cachedVan.metrics.corridorsCarved = 0
                    $seedEntry.cases += $cachedVan
                    Write-Host "  -> [$mapIdx/10] Reused cached $($cachedVan.id) (1P Vanilla unchanged)."
                    continue
                }
            }
            $caseId = "m$('{0:D2}' -f $mapIdx)_s$($seed)_$($cfg.key)"
            $imgName = "$caseId.jpg"
            $imgPath = Join-Path $panoDir $imgName
            if (Test-Path $imgPath) { Remove-Item $imgPath -Force }

            Write-Host "  -> [$mapIdx/10] Generating $caseId ($($cfg.label))..."
            $genArgs = @{
                seed = $seed
                theme = "VO"
                factorPop = 1.5
                factorDuration = 0.8
                mode = $cfg.mode
            }
            if ($cfg.mode -ne "vanilla") {
                $genArgs["spawnMode"] = $cfg.spawnMode
            }

            $genRes = Invoke-Control 27903 "start_survival_gen" $genArgs
            if (-not $genRes.ok) {
                throw "start_survival_gen failed for $caseId"
            }

            $genDeadline = (Get-Date).AddSeconds(90)
            while ($true) {
                if ((Get-Date) -gt $genDeadline) { throw "Timed out waiting for survival gen ($caseId)" }
                Start-Sleep -Milliseconds 250
                $st = Try-Control 27903 "lobby_state"
                if ($st -and -not $st.survivalGenBusy) {
                    if (-not $st.survivalGenOk) {
                        throw "Survival gen error ($caseId): $($st.survivalGenError)"
                    }
                    if ($st.inLevel -and -not $st.loading) { break }
                }
            }

            Start-Sleep -Milliseconds 350
            $capRes = Invoke-Control 27903 "capture_panorama" @{
                path = $imgPath
                resolution = $Resolution
                reveal = $true
            }
            $metrics = Invoke-Control 27903 "map_metrics" @{}
            $swarm = $null
            if ($cfg.mode -ne "vanilla") {
                $swarm = Invoke-Control 27903 "lobby_action" @{ action = "test_swarm_audit"; triggerLive = $false }
            }

            $actualFile = $capRes.path
            if (-not (Test-Path $actualFile)) {
                $pngFallback = [System.IO.Path]::ChangeExtension($imgPath, ".png")
                if (Test-Path $pngFallback) { $actualFile = $pngFallback }
                else { throw "Panorama image missing at $imgPath" }
            }
            $relImg = "$panoSubDirName/" + [System.IO.Path]::GetFileName($actualFile)
            $fileBytes = (Get-Item $actualFile).Length

            $ccSummary = ($metrics.commandCenters | ForEach-Object {
                "P$($_.index)=($($_.x),$($_.y)|mtn=$($_.minMountainCheb)|doom=$($_.nearestDoomDist)|r14=$($_.landR14)|r45=$($_.landReach45))"
            }) -join " "
            Write-Host "     OK $relImg ($([Math]::Round($fileBytes / 1024.0, 1)) KB) | $($metrics.survivalNCells)g [$ccSummary] corr=$($metrics.corridorsCarved) closeQ=$($metrics.closeDoomQuotaRolled)/$($metrics.closeDoomExempted) reroll=$($metrics.rerollCount)"

            $seedEntry.cases += @{
                id = $caseId
                configKey = $cfg.key
                configLabel = $cfg.label
                requestedSeed = $seed
                effectiveSeed = $metrics.seed
                mode = $cfg.mode
                spawnMode = $cfg.spawnMode
                playerCount = $cfg.playerCount
                image = $relImg
                sizeKB = [Math]::Round($fileBytes / 1024.0, 1)
                metrics = $metrics
                swarmAudit = $swarm
            }
        }

        $seedEntries += $seedEntry
    }

    $jsonPath = Join-Path $OutputDir "trial10_900_panorama_metrics.json"
    $seedEntries | ConvertTo-Json -Depth 12 | Set-Content -Path $jsonPath -Encoding UTF8
    Write-Host "[3/3] Done! Saved 10-map 900% trial metrics JSON to $jsonPath"
}
finally {
    if ($proc -and -not $proc.HasExited) { $proc | Stop-Process -Force -ErrorAction SilentlyContinue }
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
}
