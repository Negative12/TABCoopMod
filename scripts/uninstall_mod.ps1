# uninstall_mod.ps1
# Cleanly removes TABCoopMod files and restores the original TheyAreBillions.exe.config.

param(
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

. (Join-Path $PSScriptRoot "_resolve_paths.ps1")
$GameDir = Resolve-TabGameDir $GameDir

$configPath = "$GameDir\TheyAreBillions.exe.config"
$backupDir = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'TABCoopMod_Config_Backup'
$backupPath = Join-Path $backupDir 'TheyAreBillions.exe.config.original'
$legacyBackupPath = "$GameDir\TheyAreBillions.exe.config.bak"

if (Test-Path $backupPath) {
    Copy-Item $backupPath $configPath -Force
    Remove-Item $backupPath -Force
    Write-Host "Restored original TheyAreBillions.exe.config from $backupDir."
}
elseif (Test-Path $legacyBackupPath) {
    Copy-Item $legacyBackupPath $configPath -Force
    Remove-Item $legacyBackupPath -Force
    Write-Host "Restored original TheyAreBillions.exe.config from legacy .bak; removed it from game root."
}
else {
    Write-Host "No external config backup found; use Steam 'Verify integrity of game files' if the config needs restoring."
}

# Never leave a .bak in the game directory; it can trigger the retail anti-piracy check.
if (Test-Path $legacyBackupPath) {
    Remove-Item $legacyBackupPath -Force
}

foreach ($f in @("TABCoopMod.dll", "TABCoopMod.dll.old", "TABCoopMod.pdb", "0Harmony.dll", "CustomLevel.TABLevel", "TABCoopMod.log")) {
    $p = Join-Path $GameDir $f
    if (Test-Path $p) {
        Remove-Item $p -Force
        Write-Host "Removed $f"
    }
}
Write-Host "TABCoopMod uninstalled cleanly."
