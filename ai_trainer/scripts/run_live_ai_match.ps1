param(
    [string]$Theme = "BR",
    [int]$Seed = 20261216,
    [double]$FactorPop = 1.0,
    [double]$FactorDuration = 0.8,
    [double]$SimSpeed = 4.0,
    [double]$MaxMinutes = 18.0,
    [int]$Port = 27901,
    [string]$OutDir = "",
    [string]$OnnxPath = "",
    [string]$PlacementOnnxPath = "",
    [string]$FusedOnnxPath = "",
    [string]$MicroOnnxPath = "",
    [string]$NativeEarlyOnnxPath = "",
    [double]$NativeEarlyTemp = 0.0,
    [string]$DumpRulesOut = "",
    [string]$RecordVideo = "",
    [switch]$Deterministic,
    [switch]$HeadlessTurbo,
    [switch]$ExpPhysics,
    [switch]$NoExpPhysics
)

$ErrorActionPreference = "Stop"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
. (Join-Path $RepoRoot "scripts\_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir ""
$ExePath = Join-Path $GameDir "TheyAreBillions.exe"
$LogFile = Join-Path $GameDir "TABCoopMod.live_ai.log"

$SavesDir = Join-Path $env:USERPROFILE "Documents\My Games\They Are Billions\Saves"
$BackupDir = "D:\TAB_Saves_Backup\live_ai_match_20261216"
New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null

# 1. Iron Rule #9: External original-filename backup of ALL user saves BEFORE launching the game!
$origFiles = @(Get-ChildItem $SavesDir -File -ErrorAction SilentlyContinue)
foreach ($f in $origFiles) {
    Copy-Item $f.FullName -Destination (Join-Path $BackupDir $f.Name) -Force
}
Write-Host ("[Safety] Backed up {0} save files to {1}" -f $origFiles.Count, $BackupDir)

$existingTab = @(Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue)
if ($existingTab.Count -gt 0) {
    Write-Host ("[Yield] External TheyAreBillions process active (PID={0}); refusing to kill sibling session." -f ($existingTab.Id -join ","))
    exit 3
}
Remove-Item $LogFile -Force -ErrorAction SilentlyContinue

$proc = $null
try {
    # 2. Auto-verify loopback TCP port availability (avoids Windows Hyper-V excluded port range collisions!)
    $probeListener = $null
    try {
        $probeListener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
        $probeListener.Start()
        $probeListener.Stop()
    }
    catch {
        $fallbackListener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
        $fallbackListener.Start()
        $newPort = ([System.Net.IPEndPoint]$fallbackListener.LocalEndpoint).Port
        $fallbackListener.Stop()
        Write-Host ("[PortCheck] Port {0} unavailable on host OS; auto-selected free loopback port {1}" -f $Port, $newPort)
        $Port = $newPort
    }

    # 3. Launch TheyAreBillions.exe in 100% SilentBackground mode (0 flicker, 0 focus steal, muted BASS)
    $env:TABCOOP_SILENT_BG = "1"
    $env:TABCOOP_BG_HETERO = "0"
    if ($HeadlessTurbo) {
        if (-not $PSBoundParameters.ContainsKey("SimSpeed")) {
            $SimSpeed = 10.0
        }
        $env:TABCOOP_HEADLESS_NO_RENDER = "1"
        $env:TABCOOP_DET_SOLO = "1"
        $env:TABCOOP_EXP_PAR_LOGIC = "1"
        $env:TABCOOP_DET_PHYSICS = if ($NoExpPhysics) { "0" } else { "1" }
        $env:TABCOOP_PARALLEL_WORKERS = "8"
        $env:TABCOOP_BG_SIZE = "640x360"
        $env:TABCOOP_BG_FPS = "0"
        $env:TABCOOP_BG_AUDIO = "null"
    }
    else {
        Remove-Item Env:TABCOOP_HEADLESS_NO_RENDER -ErrorAction SilentlyContinue
        Remove-Item Env:TABCOOP_DET_SOLO -ErrorAction SilentlyContinue
        Remove-Item Env:TABCOOP_EXP_PAR_LOGIC -ErrorAction SilentlyContinue
        Remove-Item Env:TABCOOP_DET_PHYSICS -ErrorAction SilentlyContinue
        $env:TABCOOP_BG_SIZE = "1600x900"
        $env:TABCOOP_BG_FPS = "60"
        $env:TABCOOP_BG_AUDIO = "bass_muted"
    }
    $env:TABCOOP_BG_FOCUS = "1"
    $env:TABCOOP_CONTROL_PORT = "$Port"
    $env:TABCOOP_AUTO_SHOT = "0"
    $env:TABCOOP_LOG_NAME = "TABCoopMod.live_ai.log"
    $env:TABCOOP_PERF_DIAG = "1"
    Remove-Item Env:TABCOOP_TEST -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_REPLAY_SAVE -ErrorAction SilentlyContinue
    Remove-Item Env:TABCOOP_AUTO_LOAD_SAVE -ErrorAction SilentlyContinue

    Write-Host ("[Launch] Starting silent background TheyAreBillions.exe on 127.0.0.1:{0}..." -f $Port)
    $proc = Start-Process -FilePath $ExePath -WorkingDirectory $GameDir -PassThru

    # 3. Drive live match via ONNX policy sidecar
    $pyArgs = @(
        "-u", (Join-Path $PSScriptRoot "run_live_ai_match.py"),
        "--port", "$Port",
        "--theme", $Theme,
        "--seed", "$Seed",
        "--factor-pop", "$FactorPop",
        "--factor-duration", "$FactorDuration",
        "--sim-speed", "$SimSpeed",
        "--max-minutes", "$MaxMinutes"
    )
    if ($Deterministic) { $pyArgs += "--deterministic" }
    if ($HeadlessTurbo) { $pyArgs += @("--no-shots", "--bp-device", "cpu") }
    if (-not [string]::IsNullOrWhiteSpace($OutDir)) { $pyArgs += @("--out-dir", $OutDir) }
    if (-not [string]::IsNullOrWhiteSpace($OnnxPath)) { $pyArgs += @("--onnx", $OnnxPath) }
    if (-not [string]::IsNullOrWhiteSpace($PlacementOnnxPath)) { $pyArgs += @("--placement-onnx", $PlacementOnnxPath) }
    if (-not [string]::IsNullOrWhiteSpace($FusedOnnxPath)) { $pyArgs += @("--fused-onnx", $FusedOnnxPath) }
    if (-not [string]::IsNullOrWhiteSpace($MicroOnnxPath)) { $pyArgs += @("--micro-onnx", $MicroOnnxPath) }
    if (-not [string]::IsNullOrWhiteSpace($NativeEarlyOnnxPath)) { $pyArgs += @("--native-early-onnx", $NativeEarlyOnnxPath) }
    if ($NativeEarlyTemp -gt 0.0) { $pyArgs += @("--native-early-temp", "$NativeEarlyTemp") }
    if (-not [string]::IsNullOrWhiteSpace($DumpRulesOut)) { $pyArgs += @("--dump-rules-out", $DumpRulesOut) }
    if (-not [string]::IsNullOrWhiteSpace($RecordVideo)) { $pyArgs += @("--record-video", $RecordVideo) }
    & python @pyArgs
    $pyExit = $LASTEXITCODE
    Write-Host ("[LiveAI] Python driver exited with code {0}" -f $pyExit)
}
finally {
    if ($proc -and -not $proc.HasExited) {
        try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch {}
    }
    Start-Sleep -Milliseconds 500

    # Verify GameBridge & Harmony injection health in log
    if (Test-Path $LogFile) {
        $gb = Select-String -Path $LogFile -Pattern "ALL BINDINGS VERIFIED|missing=|All Harmony patches applied" | Select-Object -First 4
        foreach ($line in $gb) { Write-Host ("[LogHealth] " + $line.Line) }
    }

    # Verify & restore any missing user saves from external backup
    $restored = 0
    foreach ($f in $origFiles) {
        $dst = Join-Path $SavesDir $f.Name
        if (-not (Test-Path $dst)) {
            Copy-Item (Join-Path $BackupDir $f.Name) -Destination $dst -Force
            $restored++
        }
    }
    $afterCnt = @(Get-ChildItem $SavesDir -File -ErrorAction SilentlyContinue).Count
    Write-Host ("[Safety] Verified Saves intact: {0}/{1} files (restored={2})" -f $afterCnt, $origFiles.Count, $restored)
}
