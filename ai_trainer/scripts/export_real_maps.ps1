param(
    [int]$Port = 27901,
    [int]$StartIndex = 0,
    [int]$Count = 200,
    [int]$BaseSeed = 20261215,
    [string]$OutDir = "$PSScriptRoot\..\data\raw_maps"
)

$ErrorActionPreference = "Stop"

# Stratified 3:7 Vanilla Theme & Difficulty Sampling Schedule (per docs/33):
# - 30% Temperate baselines: BR (Deep Forest 12%), TM (Dark Moorland 8%), FA (Peaceful Lowlands 10%)
# - 70% Extreme stress themes: DS (Desolate Wasteland 30% - high noise & scarce food/wood),
#   VO (Caustic Lands 25% - dense T3 Venom/Harpy & Mutants), AL (Frozen Highlands 15% - +30% energy cost)
$ThemeBuckets = @(
    @{ Theme = "DS"; Weight = 28; PopChoices = @(1.0, 1.3, 1.5); DurChoices = @(1.0, 0.8) },
    @{ Theme = "AL"; Weight = 24; PopChoices = @(1.0, 1.3, 1.5); DurChoices = @(1.2, 1.0, 0.8) },
    @{ Theme = "VO"; Weight = 20; PopChoices = @(1.2, 1.5);      DurChoices = @(1.0, 0.8) },
    @{ Theme = "BR"; Weight = 10; PopChoices = @(0.7, 1.0, 1.3); DurChoices = @(1.2, 1.0) },
    @{ Theme = "FA"; Weight = 10; PopChoices = @(0.7, 1.0, 1.5); DurChoices = @(1.5, 1.0, 0.8) },
    @{ Theme = "TM"; Weight = 8;  PopChoices = @(1.0, 1.3);      DurChoices = @(1.2, 1.0) }
)

$Modes = @(
    @{ Mode = "mf2p";      Spawn = "separated" },
    @{ Mode = "mf2p";      Spawn = "clustered" },
    @{ Mode = "mf2p_plus"; Spawn = "separated" },
    @{ Mode = "mf3p";      Spawn = "separated" },
    @{ Mode = "mf3p";      Spawn = "clustered" },
    @{ Mode = "coop2p";    Spawn = "separated" }
)

function Invoke-ControlRpc {
    param([string]$Tool, [hashtable]$ArgsMap = @{})
    $client = New-Object System.Net.Sockets.TcpClient("127.0.0.1", $Port)
    try {
        $stream = $client.GetStream()
        $stream.ReadTimeout = 120000
        $writer = New-Object System.IO.StreamWriter($stream, (New-Object System.Text.UTF8Encoding($false)))
        $writer.AutoFlush = $true
        $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)

        $payload = @{ id = 1; tool = $Tool; args = $ArgsMap } | ConvertTo-Json -Compress -Depth 6
        $writer.WriteLine($payload)
        $respLine = $reader.ReadLine()
        if ([string]::IsNullOrWhiteSpace($respLine)) {
            throw "Empty response from ControlServer on port $Port"
        }
        return ($respLine | ConvertFrom-Json)
    }
    finally {
        $client.Close()
    }
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$resolvedOut = (Resolve-Path $OutDir).Path
Write-Host "[AI Map Exporter] Target directory: $resolvedOut (Count=$Count, Port=$Port)"

$exported = 0
$endIndex = $StartIndex + $Count
$prevLoadedSeed = -999999999

for ($i = $StartIndex; $i -lt $endIndex; $i++) {
    # Advance RNG deterministically to index $i so parallel workers produce identical stratified schedule
    $rng = New-Object System.Random(($BaseSeed -bxor ($i * 2654435761)) -band 0x7FFFFFFF)
    $roll = $rng.Next(100)
    $acc = 0
    $chosenBucket = $ThemeBuckets[0]
    foreach ($b in $ThemeBuckets) {
        $acc += $b.Weight
        if ($roll -lt $acc) {
            $chosenBucket = $b
            break
        }
    }

    $modeCfg = $Modes[$i % $Modes.Count]
    $pop = $chosenBucket.PopChoices[$rng.Next($chosenBucket.PopChoices.Length)]
    $dur = $chosenBucket.DurChoices[$rng.Next($chosenBucket.DurChoices.Length)]
    $seed = $BaseSeed + ($i * 7919)
    $theme = $chosenBucket.Theme
    $fileName = ("map_{0:D5}_{1}_{2}_{3}_s{4}.tabmap.bin" -f $i, $theme, $modeCfg.Mode, $modeCfg.Spawn, $seed)
    $outPath = Join-Path $resolvedOut $fileName
    if (Test-Path -LiteralPath $outPath) {
        $exported++
        continue
    }

    $genResp = Invoke-ControlRpc -Tool "start_survival_gen" -ArgsMap @{
        seed           = $seed
        theme          = $theme
        factorPop      = $pop
        factorDuration = $dur
        mode           = $modeCfg.Mode
        spawnMode      = $modeCfg.Spawn
    }
    if (-not $genResp.ok -or -not $genResp.result -or -not $genResp.result.started) {
        Write-Warning "[$i/$Count] Failed to trigger start_survival_gen for seed=$seed theme=$theme"
        continue
    }

    # Poll game_state + map_metrics until the new map (including Trial-10 fractured-island reroll seeds) finishes materializing
    $ready = $false
    for ($poll = 0; $poll -lt 120; $poll++) {
        Start-Sleep -Milliseconds 150
        $st = Invoke-ControlRpc -Tool "game_state"
        if ($st.ok -and $st.result -and $st.result.levelLoaded -eq $true -and $st.result.systemEnabled -eq $true -and $st.result.fadeInScene -ne $true) {
            $mm = Invoke-ControlRpc -Tool "map_metrics"
            if ($mm.ok -and $mm.result -and [int]$mm.result.seed -ne 0 -and [int]$mm.result.seed -ne $prevLoadedSeed -and [int]$mm.result.commandCenterCount -ge 1) {
                $prevLoadedSeed = [int]$mm.result.seed
                $ready = $true
                break
            }
        }
    }
    if (-not $ready) {
        Write-Warning "[$i/$endIndex] Timed out waiting for map load (seed=$seed theme=$theme)"
        continue
    }

    $expResp = Invoke-ControlRpc -Tool "export_ai_map_snapshot" -ArgsMap @{ path = $outPath }
    if ($expResp.result -and $expResp.result.ok) {
        $exported++
        Write-Host ("[{0}/{1}] Exported {2} ({3} B, CCs={4}, Dooms={5}, Bosses={6}, Zombies={7})" -f `
            $exported, $Count, $fileName, $expResp.result.bytes, $expResp.result.ccs, `
            $expResp.result.dooms, $expResp.result.bosses, $expResp.result.zombies)
    }
    else {
        Write-Warning "[$i/$Count] export_ai_map_snapshot failed: $($expResp | ConvertTo-Json -Compress)"
    }
}

Write-Host "[AI Map Exporter] Completed: $exported / $Count maps written to $resolvedOut"
