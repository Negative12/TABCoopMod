param(
    [double]$HardStopHours = 9.8
)

$ErrorActionPreference = "Continue"
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
Set-Location $RepoRoot

$AiRoot = Join-Path $RepoRoot "ai_trainer"
$WorkDir = Join-Path $AiRoot "runs\overnight_20261216"
$LogDir = Join-Path $WorkDir "logs"
$StatusJson = Join-Path $WorkDir "status.json"
$ReportMd = Join-Path $AiRoot "OVERNIGHT_REPORT_20261217.md"
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null

# Keep system awake strictly for the lifetime of this process (restored in finally, never alters permanent OS power plan)
Add-Type -Namespace Win32Wake -Name Native -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto, SetLastError = true)]
public static extern uint SetThreadExecutionState(uint esFlags);
"@ -ErrorAction SilentlyContinue
$ES_CONTINUOUS = [uint32]"0x80000000"
$ES_SYSTEM_REQUIRED = [uint32]"0x00000001"
try { [void][Win32Wake.Native]::SetThreadExecutionState($ES_CONTINUOUS -bor $ES_SYSTEM_REQUIRED) } catch {}

$tStart = Get-Date
$state = @{
    started_at = $tStart.ToString("yyyy-MM-dd HH:mm:ss")
    elapsed_hours = 0.0
    winner_macro_run = ""
    save_check = ""
    phases = @()
}

function Save-Report {
    $state.elapsed_hours = [Math]::Round(((Get-Date) - $tStart).TotalHours, 3)
    $state | ConvertTo-Json -Depth 6 | Set-Content -Path $StatusJson -Encoding utf8
    & python (Join-Path $PSScriptRoot "summarize_overnight_run.py") --status-json $StatusJson --out-md $ReportMd | Out-Null
}

function Get-ElapsedHours {
    return ((Get-Date) - $tStart).TotalHours
}

function Add-PhaseResult([string]$Name, [string]$Status, [double]$Minutes, [string]$Note) {
    $state.phases += @{
        name = $Name
        status = $Status
        minutes = [Math]::Round($Minutes, 1)
        note = $Note
    }
    Write-Host ("[{0}] [Overnight] {1} -> {2} ({3:F1} min) | {4}" -f (Get-Date -Format "HH:mm:ss"), $Name, $Status, $Minutes, $Note)
    Save-Report
}

function Stop-AnyGame {
    Get-Process *TheyAreBillions* -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 600
}

function Invoke-LoggedPython([string[]]$PyArgs, [string]$LogPath) {
    Stop-AnyGame
    & python @PyArgs 2>&1 | Tee-Object -FilePath $LogPath | ForEach-Object {
        $s = "$_"
        if ($s -match '^=== |^\[PPO |^\[Init |^\[Stage|^\[ALL DONE\]|^\[Transfer|^\[FusedPPO|^\[StageB|>>> \[WaveGate|Traceback|Error:|RuntimeError') {
            Write-Host $s
        }
    }
    return [int]$LASTEXITCODE
}

function Invoke-LiveMatch([string]$PhaseName, [string]$Theme, [int]$Seed, [double]$MaxMin, [string]$OnnxPath, [string]$OutDir, [string]$LogPath) {
    if (-not (Test-Path $OnnxPath)) {
        Add-PhaseResult $PhaseName "SKIPPED" 0.0 "missing ONNX $OnnxPath"
        return
    }
    if ((Get-ElapsedHours) + 0.15 -gt $HardStopHours) {
        Add-PhaseResult $PhaseName "SKIPPED" 0.0 "hard-stop budget reached"
        return
    }
    $remMin = [Math]::Max(8.0, [Math]::Min($MaxMin, ($HardStopHours - (Get-ElapsedHours)) * 60.0 - 4.0))
    $tp = Get-Date
    & pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "run_live_ai_match.ps1") `
        -Theme $Theme -Seed $Seed -FactorPop 1.0 -FactorDuration 0.8 -SimSpeed 4.0 `
        -MaxMinutes ([Math]::Round($remMin, 1)) -Deterministic `
        -FusedOnnxPath $OnnxPath -OutDir $OutDir 2>&1 | Out-File -FilePath $LogPath -Encoding utf8
    $code = $LASTEXITCODE
    $mins = ((Get-Date) - $tp).TotalMinutes
    $rep = Join-Path $OutDir "live_match_report.json"
    if (Test-Path $rep) {
        $j = Get-Content $rep -Raw -Encoding utf8 | ConvertFrom-Json
        $note = ("Day {0:D2} {1:D2}h | col={2} | techs={3} | {4}" -f $j.final_day, $j.final_hour, $j.peak_colonists, $j.techs_researched.Count, $j.stop_reason)
        Add-PhaseResult $PhaseName "DONE" $mins $note
    } else {
        Add-PhaseResult $PhaseName "FAILED" $mins "exit=$code (no report; see $(Split-Path $LogPath -Leaf))"
    }
}

$SavesDir = Join-Path $env:USERPROFILE "Documents\My Games\They Are Billions\Saves"
$NightBackup = "D:\TAB_Saves_Backup\overnight_20261216"
$origSaves = @()

try {
    Write-Host ("=== Overnight v10/v11 Pipeline Started at {0} (HardStop={1}h) ===" -f $tStart.ToString("yyyy-MM-dd HH:mm:ss"), $HardStopHours)

    # 0. Pre-flight: external save backup + exact ledger audit gate
    $tp0 = Get-Date
    New-Item -ItemType Directory -Force -Path $NightBackup | Out-Null
    $origSaves = @(Get-ChildItem $SavesDir -File -ErrorAction SilentlyContinue)
    foreach ($f in $origSaves) { Copy-Item $f.FullName -Destination (Join-Path $NightBackup $f.Name) -Force }
    Stop-AnyGame
    & python (Join-Path $PSScriptRoot "audit_vanilla_ledger.py") --rules (Join-Path $AiRoot "data\vanilla_zxrules_full.json") > (Join-Path $LogDir "phase0_audit.log") 2>&1
    $auditOk = ($LASTEXITCODE -eq 0)
    $state.save_check = "pre-backup=$($origSaves.Count) files"
    Add-PhaseResult "Phase 0: 预检与存档备份" ($(if ($auditOk) { "DONE" } else { "WARN" })) (((Get-Date) - $tp0).TotalMinutes) "backup=$($origSaves.Count) saves, audit_exit=$LASTEXITCODE"

    $InitV10S1 = Join-Path $AiRoot "runs\prod_vanilla_v10_s1_econ\tab_teammate_vanilla.pt"
    $InitPlace = Join-Path $AiRoot "runs\prod_vanilla_v9_fused_stageB\best_placement_fused.pt"
    $TrainScript = Join-Path $PSScriptRoot "train_v9_fused_pipeline.py"

    # 1. Phase 1: v10_solo_exact (Solo-Only, Exact Ledger, W2 -> W6 -> Full, 140 x H=160 = 11.47M steps, ~1.4h)
    $p1Name = "prod_vanilla_v10_solo_exact"
    $p1Pt = Join-Path $AiRoot "runs\$p1Name\tab_teammate_vanilla.pt"
    $p1Onnx = Join-Path $AiRoot "models\tab_teammate_fused_v10_solo.onnx"
    $tp1 = Get-Date
    Remove-Item -Recurse -Force (Join-Path $AiRoot "runs\$p1Name"), (Join-Path $AiRoot "runs\${p1Name}_stageB") -ErrorAction SilentlyContinue
    $c1 = Invoke-LoggedPython @(
        "-u", $TrainScript,
        "--solo-only", "--wave-curriculum", "--wave-start-stage", "1", "--wave-fullmatch-prob", "0.40",
        "--macro-updates", "140", "--macro-horizon", "160",
        "--gamma", "0.998", "--gae-lambda", "0.97",
        "--macro-lr", "7.0e-5", "--macro-ent", "0.009", "--critic-warmup", "16",
        "--place-updates", "0", "--seed", "202612171",
        "--init-macro-ckpt", $InitV10S1, "--init-place-ckpt", $InitPlace,
        "--run-name", $p1Name, "--fused-tag", "v10_solo"
    ) (Join-Path $LogDir "phase1_solo.log")
    $m1 = ((Get-Date) - $tp1).TotalMinutes
    Add-PhaseResult "Phase 1: v10_solo_exact (140xH160 纯单人)" ($(if ($c1 -eq 0 -and (Test-Path $p1Pt)) { "DONE" } else { "FAILED" })) $m1 "exit=$c1, log=phase1_solo.log"
    $bestSoFar = if (Test-Path $p1Pt) { $p1Pt } else { $InitV10S1 }

    # 2. Phase 2: Live Verification Run 20 (BR / 20261216)
    Invoke-LiveMatch "Phase 2: Run 20 实机 (BR/20261216)" "BR" 20261216 24.0 $p1Onnx (Join-Path $AiRoot "runs\live_match_v10_solo_exact") (Join-Path $LogDir "phase2_run20.log")

    # 3. Phase 3: v10_exact_coop (Main 3-Stage Curriculum Coop+Solo FCP, H=160, ~3.4h)
    $p3Name = "prod_vanilla_v10_exact_coop"
    $p3Pt = Join-Path $AiRoot "runs\$p3Name\tab_teammate_vanilla.pt"
    $p3Upds = 240
    # Adapt Phase 3 update count gently against target completion of Phase 3 around ~5.2h
    $avail3Sec = [Math]::Max(3600.0, (5.2 - (Get-ElapsedHours)) * 3600.0)
    $est3Upds = [int][Math]::Floor($avail3Sec / 50.0)
    $p3Upds = [Math]::Max(140, [Math]::Min(280, $est3Upds))
    $tp3 = Get-Date
    $coopSecPerUpd = 50.0
    if ((Get-ElapsedHours) -lt 7.5) {
        Remove-Item -Recurse -Force (Join-Path $AiRoot "runs\$p3Name"), (Join-Path $AiRoot "runs\${p3Name}_stageB") -ErrorAction SilentlyContinue
        $c3 = Invoke-LoggedPython @(
            "-u", $TrainScript,
            "--wave-curriculum", "--wave-start-stage", "1", "--wave-fullmatch-prob", "0.50",
            "--macro-updates", "$p3Upds", "--macro-horizon", "160",
            "--gamma", "0.998", "--gae-lambda", "0.97",
            "--macro-lr", "6.0e-5", "--macro-ent", "0.008", "--critic-warmup", "16",
            "--place-updates", "0", "--seed", "202612172",
            "--init-macro-ckpt", $bestSoFar, "--init-place-ckpt", $InitPlace,
            "--run-name", $p3Name, "--fused-tag", "v10_exact"
        ) (Join-Path $LogDir "phase3_coop.log")
        $m3 = ((Get-Date) - $tp3).TotalMinutes
        if ($m3 -gt 5.0 -and $p3Upds -gt 0) { $coopSecPerUpd = [Math]::Max(20.0, ($m3 * 60.0 - 300.0) / $p3Upds) }
        Add-PhaseResult "Phase 3: v10_exact_coop (${p3Upds}xH160 三阶段合作)" ($(if ($c3 -eq 0 -and (Test-Path $p3Pt)) { "DONE" } else { "FAILED" })) $m3 ("exit=$c3, ~{0:F1}s/upd" -f $coopSecPerUpd)
        if (Test-Path $p3Pt) { $bestSoFar = $p3Pt }
    } else {
        Add-PhaseResult "Phase 3: v10_exact_coop" "SKIPPED" 0.0 "elapsed > 7.5h"
    }

    # 4. Phase 4: v11_long_polish (Deep Full-Match Polish, gamma=0.9985, lam=0.975, fullmatch=0.80, ~2.5h)
    $p4Name = "prod_vanilla_v11_long_polish"
    $p4Pt = Join-Path $AiRoot "runs\$p4Name\tab_teammate_vanilla.pt"
    # Reserve ~1.7h at the end for Stage B (0.55h) + 3 live verification matches (1.15h)
    $targetEnd4 = $HardStopHours - 1.7
    $avail4Sec = ($targetEnd4 - (Get-ElapsedHours)) * 3600.0
    if ($avail4Sec -ge 1800.0) {
        $p4Upds = [int][Math]::Floor(($avail4Sec - 300.0) / $coopSecPerUpd)
        $p4Upds = [Math]::Max(40, [Math]::Min(240, $p4Upds))
        $tp4 = Get-Date
        Remove-Item -Recurse -Force (Join-Path $AiRoot "runs\$p4Name"), (Join-Path $AiRoot "runs\${p4Name}_stageB") -ErrorAction SilentlyContinue
        $c4 = Invoke-LoggedPython @(
            "-u", $TrainScript,
            "--wave-curriculum", "--wave-start-stage", "2", "--wave-fullmatch-prob", "0.80",
            "--macro-updates", "$p4Upds", "--macro-horizon", "160",
            "--gamma", "0.9985", "--gae-lambda", "0.975",
            "--macro-lr", "2.5e-5", "--macro-ent", "0.004", "--critic-warmup", "12",
            "--place-updates", "0", "--seed", "202612173",
            "--init-macro-ckpt", $bestSoFar, "--init-place-ckpt", $InitPlace,
            "--run-name", $p4Name, "--fused-tag", "v11_polish"
        ) (Join-Path $LogDir "phase4_polish.log")
        $m4 = ((Get-Date) - $tp4).TotalMinutes
        Add-PhaseResult "Phase 4: v11_long_polish (${p4Upds}xH160 整局精修)" ($(if ($c4 -eq 0 -and (Test-Path $p4Pt)) { "DONE" } else { "FAILED" })) $m4 "exit=$c4, gamma=0.9985"
    } else {
        Add-PhaseResult "Phase 4: v11_long_polish" "SKIPPED" 0.0 "reserved remaining window for Stage B & live runs"
    }

    # 5. Phase 5: Pick winning macro checkpoint & run Stage B fused placement re-alignment (360 updates, ~0.5h)
    $winnerRun = (& python (Join-Path $PSScriptRoot "summarize_overnight_run.py") --pick-winner $p3Name $p4Name $p1Name).Trim()
    if ([string]::IsNullOrWhiteSpace($winnerRun)) { $winnerRun = $p1Name }
    $winnerPt = Join-Path $AiRoot "runs\$winnerRun\tab_teammate_vanilla.pt"
    if (-not (Test-Path $winnerPt)) { $winnerPt = $bestSoFar }
    $state.winner_macro_run = $winnerRun
    Save-Report

    $p5Name = "prod_vanilla_v11_fused_final"
    $p5Dir = Join-Path $AiRoot "runs\$p5Name"
    $p5Onnx = Join-Path $AiRoot "models\tab_teammate_fused_v11.onnx"
    New-Item -ItemType Directory -Force -Path $p5Dir | Out-Null
    Copy-Item $winnerPt -Destination (Join-Path $p5Dir "tab_teammate_vanilla.pt") -Force
    Remove-Item -Recurse -Force (Join-Path $AiRoot "runs\${p5Name}_stageB") -ErrorAction SilentlyContinue
    $tp5 = Get-Date
    $p5Upds = if (($HardStopHours - (Get-ElapsedHours)) -lt 0.7) { 180 } else { 360 }
    $c5 = Invoke-LoggedPython @(
        "-u", $TrainScript,
        "--skip-macro",
        "--place-updates", "$p5Upds", "--place-lr", "1.4e-4", "--place-eval-every", "30",
        "--init-place-ckpt", $InitPlace,
        "--run-name", $p5Name, "--fused-tag", "v11"
    ) (Join-Path $LogDir "phase5_stageB.log")
    $m5 = ((Get-Date) - $tp5).TotalMinutes
    Add-PhaseResult "Phase 5: Stage B 合体选址对齐 (${p5Upds} updates)" ($(if ($c5 -eq 0 -and (Test-Path $p5Onnx)) { "DONE" } else { "FAILED" })) $m5 "winner=$winnerRun, exit=$c5"

    # 6. Phase 6: Multi-Map Silent Live Verification Suite (Runs 21–23)
    $finalOnnx = if (Test-Path $p5Onnx) { $p5Onnx } else { Join-Path $AiRoot "models\tab_teammate_fused.onnx" }
    Invoke-LiveMatch "Phase 6a: Run 21 实机 (BR/20261216)" "BR" 20261216 25.0 $finalOnnx (Join-Path $AiRoot "runs\live_match_v11_br_20261216") (Join-Path $LogDir "phase6a_run21.log")
    Invoke-LiveMatch "Phase 6b: Run 22 实机 (BR/20261217)" "BR" 20261217 22.0 $finalOnnx (Join-Path $AiRoot "runs\live_match_v11_br_20261217") (Join-Path $LogDir "phase6b_run22.log")
    Invoke-LiveMatch "Phase 6c: Run 23 实机 (TM/20261218)" "TM" 20261218 22.0 $finalOnnx (Join-Path $AiRoot "runs\live_match_v11_tm_20261218") (Join-Path $LogDir "phase6c_run23.log")
}
finally {
    Stop-AnyGame
    # Final save integrity verification
    $restored = 0
    foreach ($f in $origSaves) {
        $dst = Join-Path $SavesDir $f.Name
        if (-not (Test-Path $dst)) {
            Copy-Item (Join-Path $NightBackup $f.Name) -Destination $dst -Force
            $restored++
        }
    }
    $afterCnt = @(Get-ChildItem $SavesDir -File -ErrorAction SilentlyContinue).Count
    $state.save_check = "$afterCnt/$($origSaves.Count) intact (restored=$restored)"
    Save-Report
    try { [void][Win32Wake.Native]::SetThreadExecutionState($ES_CONTINUOUS) } catch {}
    Write-Host ("=== Overnight Pipeline Complete in {0:F2}h | Report -> {1} | Saves: {2} ===" -f (Get-ElapsedHours), $ReportMd, $state.save_check)
}
