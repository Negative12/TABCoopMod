# virtual_display.ps1
# Idempotent helper around the Parsec Virtual Display Driver (VDD) controller (nomi-san/parsec-vdd,
# ParsecDisplay v1.x) so automated game tests can run on an extra virtual monitor instead of the
# user's physical screen.
#
# Requirements: Parsec VDD driver installed (check: -Action Status) and ParsecDisplay.exe in
# $ToolDir (resolved via _resolve_paths.ps1). See docs/31_VIRTUAL_DISPLAY_FOR_AUTOMATED_TESTS.md.
#
# Usage:
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Ensure
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Daemon
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Status [-Json]
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action SetMode -Mode 2560x1440 -RefreshHz 60
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Remove
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Stop
#
# Output: the last line of "Ensure" (unless -Json) is machine-readable:
#   VDD_SCREEN=<DeviceName>|<X>|<Y>|<W>|<H>

param(
    [ValidateSet("Ensure", "Status", "SetMode", "Remove", "Stop", "Daemon")][string]$Action = "Status",
    [string]$ToolDir = "",
    [string]$Mode = "1920x1080",     # WxH (e.g. 1920x1080, 2560x1440)
    [int]$RefreshHz = 60,
    [int]$Index = -1,                # Target virtual display index for Remove / SetMode (-1 = auto/all)
    [switch]$EnforceMode,            # In Ensure: update mode if existing virtual display differs from -Mode/-RefreshHz
    [switch]$Json,
    [int]$TimeoutSeconds = 20,
    [int]$DaemonPollMs = 2000
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
. (Join-Path $PSScriptRoot "_resolve_paths.ps1")

if (-not ("TabVddScreenApi" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class TabVddScreenApi {
    [DllImport("user32.dll")]
    public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("shcore.dll")]
    public static extern int SetProcessDpiAwareness(int value);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    public struct DEVMODE {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    public static void EnablePerMonitorDpiV2() {
        try {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = (IntPtr)(-4)
            if (SetProcessDpiAwarenessContext(new IntPtr(-4)) != IntPtr.Zero) return;
        } catch { }
        try {
            if (SetProcessDpiAwareness(2) == 0) return;
        } catch { }
        try {
            SetProcessDPIAware();
        } catch { }
    }

    public static int[] GetPhysicalMode(string deviceName) {
        DEVMODE dm = new DEVMODE();
        dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        if (EnumDisplaySettings(deviceName, -1, ref dm)) {
            return new int[] { dm.dmPositionX, dm.dmPositionY, dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency };
        }
        return null;
    }
}
"@
}
[TabVddScreenApi]::EnablePerMonitorDpiV2()
Add-Type -AssemblyName System.Windows.Forms

$ToolDir = Resolve-ParsecVddDir $ToolDir
$exe = Join-Path $ToolDir "ParsecDisplay.exe"

function Invoke-Vdd {
    param([string[]]$ArgList)
    # ParsecDisplay is a WinExe: capture output via redirected files and treat ExitCode as primary result.
    $out = Join-Path $env:TEMP ("vdd_cli_{0}_{1}.out" -f $PID, ([Guid]::NewGuid().ToString("N").Substring(0, 8)))
    $err = Join-Path $env:TEMP ("vdd_cli_{0}_{1}.err" -f $PID, ([Guid]::NewGuid().ToString("N").Substring(0, 8)))
    try {
        $p = Start-Process -FilePath $exe -ArgumentList (@("-cli") + $ArgList) -Wait -PassThru -NoNewWindow `
            -RedirectStandardOutput $out -RedirectStandardError $err
        $parts = @()
        if (Test-Path $out) {
            $o = [System.IO.File]::ReadAllText($out, [System.Text.Encoding]::Default)
            if (-not [string]::IsNullOrWhiteSpace($o)) { $parts += $o.TrimEnd() }
        }
        if (Test-Path $err) {
            $e = [System.IO.File]::ReadAllText($err, [System.Text.Encoding]::Default)
            if (-not [string]::IsNullOrWhiteSpace($e)) { $parts += $e.TrimEnd() }
        }
        return [pscustomobject]@{
            Exit = [int]$p.ExitCode
            Text = ($parts -join "`n")
        }
    }
    finally {
        Remove-Item $out, $err -Force -ErrorAction SilentlyContinue
    }
}

function Parse-RequestedMode {
    param([string]$ModeStr)
    if ($ModeStr -match '^\s*(\d+)\s*[xX]\s*(\d+)\s*(?:[@rR](\d+))?\s*$') {
        $hz = if ($Matches[3]) { [int]$Matches[3] } else { $RefreshHz }
        return [pscustomobject]@{
            Width  = [int]$Matches[1]
            Height = [int]$Matches[2]
            Hz     = $hz
            SizeArg = ("{0}x{1}" -f [int]$Matches[1], [int]$Matches[2])
        }
    }
    throw "Invalid -Mode '$ModeStr'. Expected WxH (e.g. '1920x1080' or '2560x1440')."
}

function Get-AllPhysicalScreens {
    $screens = @([System.Windows.Forms.Screen]::AllScreens)
    $result = @()
    foreach ($s in $screens) {
        $pm = [TabVddScreenApi]::GetPhysicalMode($s.DeviceName)
        $x = if ($pm) { $pm[0] } else { $s.Bounds.X }
        $y = if ($pm) { $pm[1] } else { $s.Bounds.Y }
        $w = if ($pm -and $pm[2] -gt 0) { $pm[2] } else { $s.Bounds.Width }
        $h = if ($pm -and $pm[3] -gt 0) { $pm[3] } else { $s.Bounds.Height }
        $hz = if ($pm) { $pm[4] } else { 0 }
        $result += [pscustomobject]@{
            DeviceName = $s.DeviceName
            Primary    = [bool]$s.Primary
            X          = [int]$x
            Y          = [int]$y
            Width      = [int]$w
            Height     = [int]$h
            Hz         = [int]$hz
        }
    }
    return ,$result
}

function Get-VddAdapters {
    $list = Invoke-Vdd @("list")
    $items = @()
    $cur = $null
    foreach ($rawLine in ($list.Text -split "`r?`n")) {
        $line = $rawLine.Trim()
        if ($line -match '^Index:\s*(\d+)$') {
            if ($cur) { $items += [pscustomobject]$cur }
            $cur = [ordered]@{
                Index      = [int]$Matches[1]
                DeviceName = ""
                Number     = 0
                Name       = ""
                Width      = 0
                Height     = 0
                Hz         = 0
            }
        }
        elseif ($cur -and $line -match '^-\s*Device:\s*(\\\\\.\\DISPLAY\d+)$') {
            $cur.DeviceName = $Matches[1]
        }
        elseif ($cur -and $line -match '^-\s*Number:\s*(\d+)$') {
            $cur.Number = [int]$Matches[1]
        }
        elseif ($cur -and $line -match '^-\s*Name:\s*(.+)$') {
            $cur.Name = $Matches[1].Trim()
        }
        elseif ($cur -and $line -match '^-\s*Mode:\s*(\d+)\D+(\d+)\s*@\s*(\d+)\s*Hz') {
            $cur.Width = [int]$Matches[1]
            $cur.Height = [int]$Matches[2]
            $cur.Hz = [int]$Matches[3]
        }
    }
    if ($cur) { $items += [pscustomobject]$cur }
    return ,$items
}

function Get-VirtualScreens {
    $vdds = Get-VddAdapters
    $screens = Get-AllPhysicalScreens
    $matched = @()
    foreach ($v in $vdds) {
        $scr = $screens | Where-Object { $_.DeviceName -eq $v.DeviceName } | Select-Object -First 1
        if ($scr) {
            $matched += [pscustomobject]@{
                Index      = $v.Index
                DeviceName = $scr.DeviceName
                Primary    = $scr.Primary
                X          = $scr.X
                Y          = $scr.Y
                Width      = $scr.Width
                Height     = $scr.Height
                Hz         = $scr.Hz
            }
        }
    }
    return ,$matched
}

function Get-TrayProcesses {
    return @(Get-Process -Name ParsecDisplay -ErrorAction SilentlyContinue | Where-Object { -not $_.HasExited })
}

function Ensure-TrayRunning {
    $procs = Get-TrayProcesses
    if ($procs.Count -gt 0) {
        return $procs[0]
    }
    $p = Start-Process -FilePath $exe -ArgumentList @("-silent") -WorkingDirectory $ToolDir -PassThru
    Start-Sleep -Seconds 3
    if ($p.HasExited) {
        throw "ParsecDisplay tray exited immediately (exit=$($p.ExitCode)). Check '$ToolDir\debug.log'."
    }
    $alive = Get-TrayProcesses
    if ($alive.Count -eq 0) {
        throw "ParsecDisplay tray process did not remain running after launch. If running inside an isolated shell that kills child processes on exit, start with '-Action Daemon' in a persistent background command."
    }
    return $alive[0]
}

function Apply-VddMode {
    param([int]$TargetIndex, [pscustomobject]$ParsedMode)
    $setArg = if ($ParsedMode.Hz -gt 0) {
        @("set", "$TargetIndex", $ParsedMode.SizeArg, "r$($ParsedMode.Hz)")
    } else {
        @("set", "$TargetIndex", $ParsedMode.SizeArg)
    }
    $res = Invoke-Vdd $setArg
    if ($res.Exit -ne 0) {
        throw "Failed to set mode '$($ParsedMode.SizeArg)@$($ParsedMode.Hz)Hz' on VDD index ${TargetIndex}: $($res.Text)"
    }
    return $res
}

function Ensure-VirtualScreen {
    $parsedMode = Parse-RequestedMode $Mode

    $ver = Invoke-Vdd @("version")
    if ($ver.Exit -ne 0) {
        throw "Parsec Virtual Display Adapter is not ready (exit=$($ver.Exit)). Output:`n$($ver.Text)"
    }

    $trayProc = Ensure-TrayRunning
    $vs = Get-VirtualScreens

    if ($vs.Count -eq 0) {
        $r = Invoke-Vdd @("add")
        if ($r.Exit -lt 0) {
            throw "vdd add failed (exit=$($r.Exit)): $($r.Text)"
        }
        $addedIdx = $r.Exit
        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        do {
            Start-Sleep -Milliseconds 400
            $vs = Get-VirtualScreens
        } while ($vs.Count -eq 0 -and (Get-Date) -lt $deadline)

        if ($vs.Count -eq 0) {
            throw "Virtual display (index=$addedIdx) did not appear in Windows display topology within ${TimeoutSeconds}s."
        }

        $targetV = $vs | Where-Object { $_.Index -eq $addedIdx } | Select-Object -First 1
        if (-not $targetV) { $targetV = $vs[0] }
        if ($targetV.Width -ne $parsedMode.Width -or $targetV.Height -ne $parsedMode.Height -or ($parsedMode.Hz -gt 0 -and $targetV.Hz -ne $parsedMode.Hz)) {
            [void](Apply-VddMode -TargetIndex $targetV.Index -ParsedMode $parsedMode)
            Start-Sleep -Seconds 2
            $vs = Get-VirtualScreens
        }
    }
    elseif ($EnforceMode) {
        $targetV = if ($Index -ge 0) {
            $vs | Where-Object { $_.Index -eq $Index } | Select-Object -First 1
        } else {
            $vs[0]
        }
        if ($targetV -and ($targetV.Width -ne $parsedMode.Width -or $targetV.Height -ne $parsedMode.Height -or ($parsedMode.Hz -gt 0 -and $targetV.Hz -ne $parsedMode.Hz))) {
            [void](Apply-VddMode -TargetIndex $targetV.Index -ParsedMode $parsedMode)
            Start-Sleep -Seconds 2
            $vs = Get-VirtualScreens
        }
    }

    $chosen = if ($Index -ge 0) {
        $vs | Where-Object { $_.Index -eq $Index } | Select-Object -First 1
    } else {
        $vs[0]
    }
    if (-not $chosen) {
        $chosen = $vs[0]
    }

    return [pscustomobject]@{
        TrayPid = $trayProc.Id
        Screen  = $chosen
        All     = $vs
    }
}

switch ($Action) {
    "Status" {
        $v = Invoke-Vdd @("version")
        $tray = Get-TrayProcesses
        $screens = Get-AllPhysicalScreens
        $vdds = Get-VddAdapters
        $statusObj = [ordered]@{
            toolDir     = $ToolDir
            driverExit  = $v.Exit
            driverText  = $v.Text
            trayRunning = ($tray.Count -gt 0)
            trayPids    = @($tray | ForEach-Object { $_.Id })
            screens     = $screens
            vddAdapters = $vdds
        }
        if ($Json) {
            $statusObj | ConvertTo-Json -Depth 6
        } else {
            Write-Host $v.Text
            Write-Host ("ToolDir: {0}" -f $ToolDir)
            Write-Host ("Tray running: {0} (PIDs: {1})" -f ($tray.Count -gt 0), ($(if ($tray.Count -gt 0) { ($tray.Id -join ", ") } else { "none" })))
            foreach ($s in $screens) {
                Write-Host ("{0} primary={1} bounds=({2},{3},{4}x{5})@{6}Hz" -f $s.DeviceName, $s.Primary, $s.X, $s.Y, $s.Width, $s.Height, $s.Hz)
            }
            if ($vdds.Count -eq 0) {
                Write-Host "No virtual displays present."
            } else {
                foreach ($vd in $vdds) {
                    Write-Host ("VDD Index={0} Device={1} Number={2} Name={3} Mode={4}x{5}@{6}Hz" -f $vd.Index, $vd.DeviceName, $vd.Number, $vd.Name, $vd.Width, $vd.Height, $vd.Hz)
                }
            }
        }
    }

    "Ensure" {
        $res = Ensure-VirtualScreen
        $s = $res.Screen
        if ($Json) {
            [ordered]@{
                trayPid        = $res.TrayPid
                deviceName     = $s.DeviceName
                index          = $s.Index
                x              = $s.X
                y              = $s.Y
                width          = $s.Width
                height         = $s.Height
                hz             = $s.Hz
                virtualScreens = $res.All
            } | ConvertTo-Json -Depth 5
        } else {
            Write-Host ("VDD_SCREEN={0}|{1}|{2}|{3}|{4}" -f $s.DeviceName, $s.X, $s.Y, $s.Width, $s.Height)
        }
    }

    "SetMode" {
        $parsedMode = Parse-RequestedMode $Mode
        $vs = Get-VirtualScreens
        if ($vs.Count -eq 0) {
            throw "No virtual display active. Run '-Action Ensure' first."
        }
        $target = if ($Index -ge 0) {
            $vs | Where-Object { $_.Index -eq $Index } | Select-Object -First 1
        } else {
            $vs[0]
        }
        if (-not $target) {
            throw "Virtual display index $Index not found."
        }
        $r = Apply-VddMode -TargetIndex $target.Index -ParsedMode $parsedMode
        Start-Sleep -Seconds 1
        $updated = (Get-VirtualScreens | Where-Object { $_.Index -eq $target.Index } | Select-Object -First 1)
        if ($Json) {
            $updated | ConvertTo-Json -Depth 4
        } else {
            Write-Host $r.Text
            if ($updated) {
                Write-Host ("VDD_SCREEN={0}|{1}|{2}|{3}|{4}" -f $updated.DeviceName, $updated.X, $updated.Y, $updated.Width, $updated.Height)
            }
        }
    }

    "Daemon" {
        $res = Ensure-VirtualScreen
        $s = $res.Screen
        Write-Host ("VDD_DAEMON_READY trayPid={0}" -f $res.TrayPid)
        Write-Host ("VDD_SCREEN={0}|{1}|{2}|{3}|{4}" -f $s.DeviceName, $s.X, $s.Y, $s.Width, $s.Height)
        [Console]::Out.Flush()

        while ($true) {
            Start-Sleep -Milliseconds $DaemonPollMs
            if ((Get-TrayProcesses).Count -eq 0 -or (Get-VirtualScreens).Count -eq 0) {
                $res = Ensure-VirtualScreen
                $s = $res.Screen
                Write-Host ("VDD_DAEMON_RECOVERED trayPid={0} VDD_SCREEN={1}|{2}|{3}|{4}|{5}" -f $res.TrayPid, $s.DeviceName, $s.X, $s.Y, $s.Width, $s.Height)
                [Console]::Out.Flush()
            }
        }
    }

    "Remove" {
        $arg = if ($Index -ge 0) { @("remove", "$Index") } else { @("remove", "all") }
        $r = Invoke-Vdd $arg
        Write-Host $r.Text
        exit $r.Exit
    }

    "Stop" {
        Invoke-Vdd @("remove", "all") | Out-Null
        Start-Sleep -Milliseconds 400
        Get-Process -Name ParsecDisplay -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Write-Host "stopped"
    }
}
