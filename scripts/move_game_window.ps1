# move_game_window.ps1
# Moves matching game window(s) (e.g., TheyAreBillions) onto the Parsec virtual display so that
# automated runs never occupy the user's physical primary screen or steal focus.
# Supports single-instance, multi-instance (2P/3P), optional tiling, and continuous watcher mode.
# By default, only window position is changed (window size and Configuration.txt stay untouched).
#
# Usage:
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/move_game_window.ps1
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/move_game_window.ps1 -ExpectedCount 2 -Layout TileHorizontal
#   pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/move_game_window.ps1 -WatchSeconds 180
#
# Exit codes (one-shot): 0 moved/already placed, 1 window(s) not found in time, 2 no virtual display.

param(
    [string]$ProcessName = "TheyAreBillions",
    [int[]]$ProcessId = @(),
    [int]$ExpectedCount = 1,
    [ValidateSet("Overlap", "TileHorizontal", "TileGrid")][string]$Layout = "Overlap",
    [switch]$FitToVirtualScreen,
    [switch]$RestoreIfMinimized,
    [int]$TimeoutSeconds = 60,
    [int]$WatchSeconds = 0,         # > 0: keep watching for N seconds; < 0: watch until StopSignalFile exists
    [int]$WatchIntervalMs = 250,
    [string]$StopSignalFile = "",
    [int]$MinWidth = 200,
    [int]$MinHeight = 150,
    [string]$TargetDevice = "",
    [string]$Mode = "1920x1080",
    [int]$RefreshHz = 60,
    [string]$ToolDir = ""
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

if (-not ("TabWin32Move" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class TabWin32Move {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT {
        public int Left, Top, Right, Bottom;
    }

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

    [DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int value);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const int SW_SHOWNOACTIVATE = 4;

    public static void EnablePerMonitorDpiV2() {
        try {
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
            return new int[] { dm.dmPositionX, dm.dmPositionY, dm.dmPelsWidth, dm.dmPelsHeight };
        }
        return null;
    }

    public class WinInfo {
        public uint Pid;
        public IntPtr Hwnd;
        public int Left, Top, Width, Height;
        public bool Iconic;
    }

    public static List<WinInfo> FindLargestWindows(uint[] targetPids, int minW, int minH) {
        var want = new HashSet<uint>(targetPids);
        var bestByPid = new Dictionary<uint, WinInfo>();
        EnumWindows((h, lp) => {
            if (!IsWindowVisible(h)) return true;
            uint procId;
            GetWindowThreadProcessId(h, out procId);
            if (!want.Contains(procId)) return true;
            RECT r;
            if (!GetWindowRect(h, out r)) return true;
            bool iconic = IsIconic(h);
            int w = Math.Max(0, r.Right - r.Left);
            int hgt = Math.Max(0, r.Bottom - r.Top);
            if (!iconic && (w < minW || hgt < minH)) return true;

            long area = iconic ? 1 : (long)w * hgt;
            WinInfo prev;
            if (!bestByPid.TryGetValue(procId, out prev) || area > (prev.Iconic ? 1 : (long)prev.Width * prev.Height)) {
                bestByPid[procId] = new WinInfo {
                    Pid = procId,
                    Hwnd = h,
                    Left = r.Left,
                    Top = r.Top,
                    Width = w,
                    Height = hgt,
                    Iconic = iconic
                };
            }
            return true;
        }, IntPtr.Zero);

        var list = new List<WinInfo>(bestByPid.Values);
        list.Sort((a, b) => a.Pid.CompareTo(b.Pid));
        return list;
    }
}
"@
}
[TabWin32Move]::EnablePerMonitorDpiV2()
Add-Type -AssemblyName System.Windows.Forms

function Resolve-TargetVirtualScreen {
    $vddArgs = @(
        "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
        "-File", (Join-Path $PSScriptRoot "virtual_display.ps1"),
        "-Action", "Ensure",
        "-Mode", $Mode,
        "-RefreshHz", "$RefreshHz",
        "-Json"
    )
    if (-not [string]::IsNullOrWhiteSpace($ToolDir)) {
        $vddArgs += @("-ToolDir", $ToolDir)
    }
    $jsonOut = (& pwsh @vddArgs | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($jsonOut)) {
        return $null
    }
    $vddInfo = $jsonOut | ConvertFrom-Json
    $selected = $null
    if (-not [string]::IsNullOrWhiteSpace($TargetDevice) -and $vddInfo.virtualScreens) {
        $selected = $vddInfo.virtualScreens | Where-Object { $_.DeviceName -eq $TargetDevice } | Select-Object -First 1
    }
    if (-not $selected) {
        $selected = $vddInfo
    }
    $devName = [string]$selected.deviceName
    if ([string]::IsNullOrWhiteSpace($devName)) { $devName = [string]$selected.DeviceName }
    if ([string]::IsNullOrWhiteSpace($devName)) { return $null }

    $pm = [TabWin32Move]::GetPhysicalMode($devName)
    if ($pm -and $pm[2] -gt 0) {
        return [pscustomobject]@{
            DeviceName = $devName
            X          = [int]$pm[0]
            Y          = [int]$pm[1]
            Width      = [int]$pm[2]
            Height     = [int]$pm[3]
        }
    }

    $scr = [System.Windows.Forms.Screen]::AllScreens | Where-Object { $_.DeviceName -eq $devName } | Select-Object -First 1
    if (-not $scr) { return $null }
    return [pscustomobject]@{
        DeviceName = $devName
        X          = [int]$scr.Bounds.X
        Y          = [int]$scr.Bounds.Y
        Width      = [int]$scr.Bounds.Width
        Height     = [int]$scr.Bounds.Height
    }
}

function Get-CandidatePids {
    if ($ProcessId -and $ProcessId.Count -gt 0) {
        $alive = @()
        foreach ($candidatePid in $ProcessId) {
            $p = Get-Process -Id $candidatePid -ErrorAction SilentlyContinue
            if ($p -and -not $p.HasExited) {
                $alive += [uint32]$candidatePid
            }
        }
        return ,$alive
    }

    $procs = @(
        Get-Process -Name $ProcessName -ErrorAction SilentlyContinue |
            Where-Object { -not $_.HasExited } |
            Sort-Object { try { $_.StartTime.Ticks } catch { [long]::MaxValue } }, Id
    )
    $ids = @()
    foreach ($p in $procs) {
        $ids += [uint32]$p.Id
    }
    return ,$ids
}

function Sort-WindowsByPidOrder {
    param(
        [uint32[]]$OrderedPids,
        [System.Collections.Generic.List[TabWin32Move+WinInfo]]$Windows
    )
    $ordered = New-Object 'System.Collections.Generic.List[TabWin32Move+WinInfo]'
    foreach ($targetPid in $OrderedPids) {
        foreach ($w in $Windows) {
            if ($w.Pid -eq $targetPid) {
                $ordered.Add($w)
                break
            }
        }
    }
    return ,$ordered
}

$script:OverflowWarned = $false

function Move-MatchedWindows {
    param(
        [pscustomobject]$TargetScreen,
        [System.Collections.Generic.List[TabWin32Move+WinInfo]]$Windows,
        [hashtable]$AlreadyLoggedMove
    )

    $count = $Windows.Count
    if ($count -eq 0) { return 0 }

    $cols = switch ($Layout) {
        "TileHorizontal" { $count }
        "TileGrid"       { [int][Math]::Ceiling([Math]::Sqrt($count)) }
        default          { 1 }
    }
    $rows = if ($Layout -eq "TileGrid") { [int][Math]::Ceiling($count / [double]$cols) } else { 1 }
    $cellW = [int][Math]::Max(200, [Math]::Floor($TargetScreen.Width / [double]$cols))
    $cellH = [int][Math]::Max(150, [Math]::Floor($TargetScreen.Height / [double]$rows))

    $movedCount = 0
    for ($i = 0; $i -lt $count; $i++) {
        $win = $Windows[$i]
        if ($win.Iconic -and $RestoreIfMinimized) {
            [void][TabWin32Move]::ShowWindow($win.Hwnd, [TabWin32Move]::SW_SHOWNOACTIVATE)
        }

        if ($Layout -eq "Overlap") {
            $tx = $TargetScreen.X
            $ty = $TargetScreen.Y
            $tw = $TargetScreen.Width
            $th = $TargetScreen.Height
        }
        elseif ($Layout -eq "TileHorizontal") {
            if ($FitToVirtualScreen) {
                $tx = $TargetScreen.X + ($i * $cellW)
                $ty = $TargetScreen.Y
                $tw = $cellW
                $th = $TargetScreen.Height
            } else {
                $spanX = [Math]::Max(0, $TargetScreen.Width - 360)
                $stepX = if ($count -gt 1) { [int][Math]::Floor($spanX / ($count - 1)) } else { 0 }
                $tx = $TargetScreen.X + ($i * $stepX)
                $ty = $TargetScreen.Y
                $tw = $win.Width
                $th = $win.Height
            }
        }
        else {
            $col = $i % $cols
            $row = [int][Math]::Floor($i / [double]$cols)
            if ($FitToVirtualScreen) {
                $tx = $TargetScreen.X + ($col * $cellW)
                $ty = $TargetScreen.Y + ($row * $cellH)
                $tw = $cellW
                $th = $cellH
            } else {
                $spanX = [Math]::Max(0, $TargetScreen.Width - 360)
                $spanY = [Math]::Max(0, $TargetScreen.Height - 240)
                $stepX = if ($cols -gt 1) { [int][Math]::Floor($spanX / ($cols - 1)) } else { 0 }
                $stepY = if ($rows -gt 1) { [int][Math]::Floor($spanY / ($rows - 1)) } else { 0 }
                $tx = $TargetScreen.X + ($col * $stepX)
                $ty = $TargetScreen.Y + ($row * $stepY)
                $tw = $win.Width
                $th = $win.Height
            }
        }

        $needsMove = ([Math]::Abs($win.Left - $tx) -gt 2) -or ([Math]::Abs($win.Top - $ty) -gt 2)
        if ($FitToVirtualScreen) {
            $needsMove = $needsMove -or ([Math]::Abs($win.Width - $tw) -gt 2) -or ([Math]::Abs($win.Height - $th) -gt 2)
        }

        if ($needsMove) {
            $flags = [TabWin32Move]::SWP_NOZORDER -bor [TabWin32Move]::SWP_NOACTIVATE
            if (-not $FitToVirtualScreen) {
                $flags = $flags -bor [TabWin32Move]::SWP_NOSIZE
            }
            [void][TabWin32Move]::SetWindowPos($win.Hwnd, [IntPtr]::Zero, $tx, $ty, $tw, $th, $flags)
            $r = New-Object TabWin32Move+RECT
            [void][TabWin32Move]::GetWindowRect($win.Hwnd, [ref]$r)
            $actualW = $r.Right - $r.Left
            $actualH = $r.Bottom - $r.Top

            if (-not $script:OverflowWarned -and $TargetScreen.X -lt 0 -and ($r.Left + $actualW) -gt 0) {
                $script:OverflowWarned = $true
                Write-Warning ("Virtual display '{0}' is left of primary (X={1}) and window width ({2}px) spills onto primary monitor. Place virtual display right of primary or set -Mode {2}x{3}." -f $TargetScreen.DeviceName, $TargetScreen.X, $actualW, $actualH)
            }

            $movedCount++
            $key = "{0}:{1}:{2}" -f $win.Pid, $r.Left, $r.Top
            if (-not $AlreadyLoggedMove -or -not $AlreadyLoggedMove.ContainsKey($key)) {
                if ($AlreadyLoggedMove) { $AlreadyLoggedMove[$key] = $true }
                Write-Host ("moved window of pid={0} to ({1},{2}) -> rect=({3},{4},{5},{6}) on {7}" -f $win.Pid, $tx, $ty, $r.Left, $r.Top, $r.Right, $r.Bottom, $TargetScreen.DeviceName)
            }
        }
    }
    return $movedCount
}

$vs = Resolve-TargetVirtualScreen
if (-not $vs) {
    Write-Error "no virtual display available"
    exit 2
}

$loggedMoves = @{}
$isWatcher = ($WatchSeconds -ne 0) -or (-not [string]::IsNullOrWhiteSpace($StopSignalFile))

if ($isWatcher) {
    $deadline = if ($WatchSeconds -gt 0) { (Get-Date).AddSeconds($WatchSeconds) } else { [DateTime]::MaxValue }
    Write-Host ("watching windows for '{0}' -> {1} ({2},{3} {4}x{5}) layout={6}" -f $ProcessName, $vs.DeviceName, $vs.X, $vs.Y, $vs.Width, $vs.Height, $Layout)
    while ((Get-Date) -lt $deadline) {
        if (-not [string]::IsNullOrWhiteSpace($StopSignalFile) -and (Test-Path $StopSignalFile)) {
            break
        }
        $pmCheck = [TabWin32Move]::GetPhysicalMode($vs.DeviceName)
        if (-not $pmCheck -or $pmCheck[2] -le 0) {
            $reVs = Resolve-TargetVirtualScreen
            if ($reVs) { $vs = $reVs }
        } else {
            $vs.X = $pmCheck[0]; $vs.Y = $pmCheck[1]; $vs.Width = $pmCheck[2]; $vs.Height = $pmCheck[3]
        }

        $pids = Get-CandidatePids
        if ($pids.Count -gt 0) {
            $wins = Sort-WindowsByPidOrder -OrderedPids $pids -Windows ([TabWin32Move]::FindLargestWindows([uint32[]]$pids, $MinWidth, $MinHeight))
            if ($wins.Count -gt 0) {
                [void](Move-MatchedWindows -TargetScreen $vs -Windows $wins -AlreadyLoggedMove $loggedMoves)
            }
        }
        Start-Sleep -Milliseconds $WatchIntervalMs
    }
    exit 0
}

# One-shot mode
$targetNeed = if ($ProcessId -and $ProcessId.Count -gt 0 -and $ExpectedCount -le 1) {
    $ProcessId.Count
} else {
    $ExpectedCount
}

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$foundWins = $null
while ($true) {
    $wins = $null
    $pids = Get-CandidatePids
    if ($ProcessId -and $ProcessId.Count -gt 0 -and $pids.Count -eq 0) {
        Write-Host "specified game process(es) exited before window appeared"
        exit 1
    }

    if ($pids.Count -gt 0) {
        $wins = Sort-WindowsByPidOrder -OrderedPids $pids -Windows ([TabWin32Move]::FindLargestWindows([uint32[]]$pids, $MinWidth, $MinHeight))
        if ($targetNeed -le 0) {
            if ($wins.Count -gt 0) { $foundWins = $wins; break }
        }
        elseif ($wins.Count -ge $targetNeed) {
            $foundWins = $wins
            break
        }
    }

    if ($targetNeed -le 0 -or (Get-Date) -ge $deadline) {
        if ($wins -and $wins.Count -gt 0) {
            $foundWins = $wins
        }
        break
    }
    Start-Sleep -Milliseconds 300
}

if (-not $foundWins -or $foundWins.Count -eq 0) {
    Write-Host ("game window not found within {0}s (process={1})" -f $TimeoutSeconds, $ProcessName)
    exit 1
}

[void](Move-MatchedWindows -TargetScreen $vs -Windows $foundWins -AlreadyLoggedMove $loggedMoves)
if ($targetNeed -gt 0 -and $foundWins.Count -lt $targetNeed) {
    Write-Warning ("Expected {0} game window(s) within {1}s, moved {2}." -f $targetNeed, $TimeoutSeconds, $foundWins.Count)
    exit 1
}
exit 0
