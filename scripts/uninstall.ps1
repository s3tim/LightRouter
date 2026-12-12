param(
    [switch]$RemoveData,
    [switch]$Force
)

$ErrorActionPreference = "Stop"

$running = Get-Process LightRouter -ErrorAction SilentlyContinue
if ($running) {
    if (-not $Force) {
        throw "LightRouter is running. Exit it from the tray first, or run with -Force."
    }
    $running | Stop-Process -Force
    Write-Host "Stopped running LightRouter process."
}

Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "LightRouter" -ErrorAction SilentlyContinue
Write-Host "Autostart disabled."

$shortcut = Join-Path ([Environment]::GetFolderPath("Programs")) "LightRouter.lnk"
Remove-Item $shortcut -Force -ErrorAction SilentlyContinue

$appDir = Join-Path $env:LOCALAPPDATA "LightRouter\app"
Remove-Item $appDir -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "Application files removed."

if ($RemoveData) {
    $dataDir = Join-Path $env:LOCALAPPDATA "LightRouter"
    Remove-Item $dataDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "Configuration, secrets and statistics removed." -ForegroundColor Yellow
}
else {
    Write-Host "Data kept in $env:LOCALAPPDATA\LightRouter (use -RemoveData to delete it)."
}
