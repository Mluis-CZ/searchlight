<#
.SYNOPSIS
    Uninstalls Searchlight.

.DESCRIPTION
    Stops the running process, removes the installed files, Start Menu/Desktop
    shortcuts, and the Run-at-startup registration. Keeps the local index and
    settings unless -RemoveData is specified.

.EXAMPLE
    .\uninstall.ps1
    .\uninstall.ps1 -RemoveData
#>
param(
    [switch]$RemoveData
)

$ErrorActionPreference = "Stop"

$appName    = "Searchlight"
$installDir = Join-Path $env:LOCALAPPDATA "Programs\Searchlight"
$dataDir    = Join-Path $env:LOCALAPPDATA "Searchlight"

Write-Host "==> Uninstalling $appName..." -ForegroundColor Cyan

Get-Process -Name "Searchlight.App" -ErrorAction SilentlyContinue | Stop-Process -Force

Remove-Item "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run\Searchlight" -ErrorAction SilentlyContinue

$links = @(
    (Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\$appName.lnk"),
    (Join-Path ([Environment]::GetFolderPath("Desktop")) "$appName.lnk")
)
foreach ($link in $links) {
    if (Test-Path $link) { Remove-Item $link -Force }
}

if (Test-Path $installDir) {
    Remove-Item $installDir -Recurse -Force
    Write-Host "    Removed $installDir" -ForegroundColor DarkGray
}

if ($RemoveData -and (Test-Path $dataDir)) {
    Remove-Item $dataDir -Recurse -Force
    Write-Host "    Removed data/index at $dataDir" -ForegroundColor DarkGray
}
elseif (Test-Path $dataDir) {
    Write-Host "    Kept local index/settings at $dataDir (use -RemoveData to delete)" -ForegroundColor DarkGray
}

Write-Host "==> $appName uninstalled." -ForegroundColor Green
