# _resolve_paths.ps1
# Shared path resolution helpers so scripts avoid hardcoded local machine paths.

function Resolve-TabRepoRoot {
    return (Split-Path -Parent $PSScriptRoot)
}

function Resolve-TabGameDir {
    param([string]$ExplicitGameDir = "")

    if (-not [string]::IsNullOrWhiteSpace($ExplicitGameDir)) {
        return $ExplicitGameDir
    }
    if (-not [string]::IsNullOrWhiteSpace($env:TAB_GAME_DIR) -and (Test-Path (Join-Path $env:TAB_GAME_DIR "TheyAreBillions.exe"))) {
        return $env:TAB_GAME_DIR
    }

    $candidates = New-Object System.Collections.Generic.List[string]
    try {
        $steamPath = (Get-ItemProperty -Path "HKCU:\Software\Valve\Steam" -Name "SteamPath" -ErrorAction SilentlyContinue).SteamPath
        if (-not [string]::IsNullOrWhiteSpace($steamPath)) {
            $steamPath = $steamPath -replace "/", "\"
            $candidates.Add((Join-Path $steamPath "steamapps\common\They Are Billions"))
            $vdf = Join-Path $steamPath "steamapps\libraryfolders.vdf"
            if (Test-Path $vdf) {
                $matches = Select-String -Path $vdf -Pattern '"path"\s+"([^"]+)"' -AllMatches
                foreach ($m in $matches.Matches) {
                    $lib = ($m.Groups[1].Value -replace '\\\\', '\')
                    $candidates.Add((Join-Path $lib "steamapps\common\They Are Billions"))
                }
            }
        }
    } catch { }

    foreach ($drv in @("C", "D", "E", "F")) {
        $candidates.Add("${drv}:\Program Files (x86)\Steam\steamapps\common\They Are Billions")
        $candidates.Add("${drv}:\SteamLibrary\steamapps\common\They Are Billions")
    }

    foreach ($c in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($c) -and (Test-Path (Join-Path $c "TheyAreBillions.exe"))) {
            return $c
        }
    }

    throw "Could not locate They Are Billions game directory. Pass -GameDir or set `$env:TAB_GAME_DIR."
}

function Resolve-TabSavePath {
    param([string]$FileName = "1_Backup.zxsav")
    $docs = [Environment]::GetFolderPath('MyDocuments')
    return (Join-Path $docs "My Games\They Are Billions\Saves\$FileName")
}

function Resolve-ParsecVddDir {
    param([string]$ExplicitToolDir = "")

    if (-not [string]::IsNullOrWhiteSpace($ExplicitToolDir)) {
        if (Test-Path (Join-Path $ExplicitToolDir "ParsecDisplay.exe")) {
            return $ExplicitToolDir
        }
        throw "ParsecDisplay.exe not found in explicit ToolDir: $ExplicitToolDir"
    }

    $repoRoot = Resolve-TabRepoRoot
    $candidates = New-Object System.Collections.Generic.List[string]
    foreach ($envDir in @($env:TAB_VDD_DIR, $env:PARSEC_VDD_DIR)) {
        if (-not [string]::IsNullOrWhiteSpace($envDir)) {
            $candidates.Add($envDir)
        }
    }
    $candidates.Add((Join-Path $repoRoot "scripts\.tools\ParsecVDisplay\bin"))
    $candidates.Add((Join-Path $repoRoot "scripts\.tools\ParsecVDisplay"))
    foreach ($drv in @("D", "C", "E")) {
        $candidates.Add("${drv}:\Tools\ParsecVDisplay\bin")
        $candidates.Add("${drv}:\Tools\ParsecVDisplay")
    }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $candidates.Add((Join-Path $env:LOCALAPPDATA "Programs\ParsecVDisplay\bin"))
        $candidates.Add((Join-Path $env:LOCALAPPDATA "Programs\ParsecVDisplay"))
    }

    foreach ($c in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($c) -and (Test-Path (Join-Path $c "ParsecDisplay.exe"))) {
            return $c
        }
    }

    $cmd = Get-Command "ParsecDisplay.exe" -ErrorAction SilentlyContinue
    if ($cmd -and -not [string]::IsNullOrWhiteSpace($cmd.Source)) {
        return (Split-Path -Parent $cmd.Source)
    }

    throw "ParsecDisplay.exe not found. Pass -ToolDir, set `$env:TAB_VDD_DIR, or install ParsecVDisplay to D:\Tools\ParsecVDisplay\bin (see docs/31_VIRTUAL_DISPLAY_FOR_AUTOMATED_TESTS.md)."
}
