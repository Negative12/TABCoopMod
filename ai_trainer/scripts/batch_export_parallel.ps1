param(
    [int]$Workers = 3,
    [int]$StartIndex = 100,
    [int]$MapsPerWorker = 56,
    [int]$BasePort = 27921,
    [int]$BaseSeed = 20261216,
    [string]$OutDir = "$PSScriptRoot\..\data\real_maps"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repoRoot "scripts\_resolve_paths.ps1")
$gameDir = Resolve-TabGameDir ""
$exe = Join-Path $gameDir "TheyAreBillions.exe"
$exportScript = Join-Path $PSScriptRoot "export_real_maps.ps1"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

$procs = @()
$jobs = @()
try {
    for ($w = 0; $w -lt $Workers; $w++) {
        $port = $BasePort + $w
        $env:TABCOOP_CONTROL_PORT = "$port"
        $env:TABCOOP_SILENT_BG = "1"
        $env:TABCOOP_BG_SIZE = "1280x720"
        $env:TABCOOP_BG_AUDIO = "bass_muted"
        $env:TABCOOP_AUTO_SHOT = "0"
        Remove-Item Env:TABCOOP_TEST -ErrorAction SilentlyContinue
        Remove-Item Env:TABCOOP_REPLAY_SAVE -ErrorAction SilentlyContinue
        Remove-Item Env:TABCOOP_AUTO_LOAD_SAVE -ErrorAction SilentlyContinue

        $p = Start-Process -FilePath $exe -WorkingDirectory $gameDir -PassThru
        $procs += $p
        Write-Host "[BatchExport] Launched silent worker $w (PID=$($p.Id), Port=$port)"
        Start-Sleep -Milliseconds 1200
    }

    # Wait for all ControlServer TCP ports to accept connections & reach MainMenu
    for ($w = 0; $w -lt $Workers; $w++) {
        $port = $BasePort + $w
        $ok = $false
        for ($t = 0; $t -lt 90; $t++) {
            Start-Sleep -Seconds 1
            try {
                $tc = New-Object System.Net.Sockets.TcpClient("127.0.0.1", $port)
                $st = $tc.GetStream()
                $st.ReadTimeout = 5000
                $wr = New-Object System.IO.StreamWriter($st, (New-Object System.Text.UTF8Encoding($false)))
                $wr.AutoFlush = $true
                $rd = New-Object System.IO.StreamReader($st, [System.Text.Encoding]::UTF8)
                $wr.WriteLine('{"id":1,"tool":"game_state","args":{}}')
                $line = $rd.ReadLine()
                $tc.Close()
                if (-not [string]::IsNullOrWhiteSpace($line)) {
                    $resp = $line | ConvertFrom-Json
                    if ($resp.ok -and $resp.result -and $resp.result.systemEnabled -eq $true -and $resp.result.fadeInScene -ne $true) {
                        $ok = $true
                        break
                    }
                }
            }
            catch {}
        }
        if (-not $ok) {
            throw "Silent worker $w on port $port did not reach MainMenu within 90s"
        }
        Write-Host "[BatchExport] Worker $w (port $port) ready at MainMenu"
    }

    for ($w = 0; $w -lt $Workers; $w++) {
        $port = $BasePort + $w
        $sIdx = $StartIndex + ($w * $MapsPerWorker)
        $jobs += Start-Job -ScriptBlock {
            param($scriptPath, $pPort, $pStart, $pCount, $pSeed, $pOut)
            & pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $scriptPath `
                -Port $pPort -StartIndex $pStart -Count $pCount -BaseSeed $pSeed -OutDir $pOut
        } -ArgumentList $exportScript, $port, $sIdx, $MapsPerWorker, $BaseSeed, $OutDir
    }

    Write-Host "[BatchExport] Waiting for $($jobs.Count) parallel map export jobs ($($Workers * $MapsPerWorker) maps)..."
    Wait-Job -Job $jobs | Out-Null
    foreach ($j in $jobs) {
        Receive-Job -Job $j
        Remove-Job -Job $j -Force
    }
}
finally {
    foreach ($p in $procs) {
        if ($p -and -not $p.HasExited) {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        }
    }
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
    Write-Host "[BatchExport] All silent TheyAreBillions workers terminated cleanly."
}

$totalMaps = (Get-ChildItem -File $OutDir -Filter "*.tabmap.bin").Count
Write-Host "[BatchExport] Total .tabmap.bin files in real_maps: $totalMaps"
Get-ChildItem -File $OutDir -Filter "*.tabmap.bin" |
    ForEach-Object { ($_.Name -split '_')[2] } | Group-Object | Select-Object Name, Count | Format-Table -AutoSize
