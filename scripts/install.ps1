param(
    [string]$Source,
    [switch]$NoAutostart,
    [switch]$NoStart
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

if (-not $Source) {
    $Source = Join-Path $root "dist\LightRouter-win-x64\LightRouter.exe"
}
if (-not (Test-Path $Source)) {
    throw "LightRouter.exe not found at '$Source'. Run scripts\publish.ps1 first or pass -Source <path>."
}

$installDir = Join-Path $env:LOCALAPPDATA "LightRouter\app"
$target = Join-Path $installDir "LightRouter.exe"

$running = Get-Process LightRouter -ErrorAction SilentlyContinue
if ($running) {
    throw "LightRouter is running. Exit it from the tray before installing (the EXE file is locked)."
}

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
Copy-Item -LiteralPath $Source -Destination $target -Force
Write-Host "Installed: $target" -ForegroundColor Green

# Start menu shortcut (per-user, no administrator rights).
try {
    $programs = [Environment]::GetFolderPath("Programs")
    $shortcutPath = Join-Path $programs "LightRouter.lnk"
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $target
    $shortcut.Arguments = "--tray"
    $shortcut.WorkingDirectory = $installDir
    $shortcut.IconLocation = "$target,0"
    $shortcut.Description = "LightRouter - local AI API router"
    $shortcut.Save()
    Write-Host "Start menu shortcut: $shortcutPath"
}
catch {
    Write-Warning "Could not create the Start menu shortcut: $($_.Exception.Message)"
}

# Autostart under HKCU.
if (-not $NoAutostart) {
    $runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
    New-Item -Path $runKey -Force | Out-Null
    Set-ItemProperty -Path $runKey -Name "LightRouter" -Value "`"$target`" --tray --autostart"
    Write-Host "Autostart enabled (HKCU)."
}

if (-not $NoStart) {
    Start-Process -FilePath $target -ArgumentList @("--tray")
    Write-Host "Started. Look for the LightRouter icon in the notification area."
}

Write-Host ""
Write-Host "Panel:  http://127.0.0.1:18787/"
Write-Host "Data:   $env:LOCALAPPDATA\LightRouter"
