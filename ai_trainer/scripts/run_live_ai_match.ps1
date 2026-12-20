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
    [string]$DumpRulesOut = "",
    [string]$RecordVideo = "",
    [switch]$Deterministic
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

Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
Remove-Item $LogFile -Force -ErrorAction SilentlyContinue

$proc = $null
try {
    # 2. Launch TheyAreBillions.exe in 100% SilentBackground mode (0 flicker, 0 focus steal, muted BASS)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $ExePath
    $psi.WorkingDirectory = $GameDir
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables["TABCOOP_SILENT_BG"] = "1"
    $psi.EnvironmentVariables["TABCOOP_BG_HETERO"] = "0"
    $psi.EnvironmentVariables["TABCOOP_BG_SIZE"] = "1600x900"
    $psi.EnvironmentVariables["TABCOOP_BG_FPS"] = "60"
    $psi.EnvironmentVariables["TABCOOP_BG_FOCUS"] = "1"
    $psi.EnvironmentVariables["TABCOOP_BG_AUDIO"] = "bass_muted"
    $psi.EnvironmentVariables["TABCOOP_CONTROL_PORT"] = "$Port"
    $psi.EnvironmentVariables["TABCOOP_AUTO_SHOT"] = "0"
    $psi.EnvironmentVariables["TABCOOP_LOG_NAME"] = "TABCoopMod.live_ai.log"
    $psi.EnvironmentVariables["TABCOOP_PERF_DIAG"] = "1"

    Write-Host ("[Launch] Starting silent background TheyAreBillions.exe on 127.0.0.1:{0}..." -f $Port)
    $proc = [System.Diagnostics.Process]::Start($psi)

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
    if (-not [string]::IsNullOrWhiteSpace($OutDir)) { $pyArgs += @("--out-dir", $OutDir) }
    if (-not [string]::IsNullOrWhiteSpace($OnnxPath)) { $pyArgs += @("--onnx", $OnnxPath) }
    if (-not [string]::IsNullOrWhiteSpace($PlacementOnnxPath)) { $pyArgs += @("--placement-onnx", $PlacementOnnxPath) }
    if (-not [string]::IsNullOrWhiteSpace($FusedOnnxPath)) { $pyArgs += @("--fused-onnx", $FusedOnnxPath) }
    if (-not [string]::IsNullOrWhiteSpace($MicroOnnxPath)) { $pyArgs += @("--micro-onnx", $MicroOnnxPath) }
    if (-not [string]::IsNullOrWhiteSpace($DumpRulesOut)) { $pyArgs += @("--dump-rules-out", $DumpRulesOut) }
    if (-not [string]::IsNullOrWhiteSpace($RecordVideo)) { $pyArgs += @("--record-video", $RecordVideo) }
    & python @pyArgs
    $pyExit = $LASTEXITCODE
    Write-Host ("[LiveAI] Python driver exited with code {0}" -f $pyExit)
}
finally {
    if ($proc -and -not $proc.HasExited) {
        try { $proc.Kill() } catch {}
    }
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force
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
