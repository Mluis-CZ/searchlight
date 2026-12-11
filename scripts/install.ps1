<#
.SYNOPSIS
    Installs Searchlight on this PC by running the newest dist\Searchlight-v*-Setup.exe silently.

.DESCRIPTION
    Uses the real Inno Setup installer, so a dev install lands in exactly the same folder
    (%LOCALAPPDATA%\Programs\Searchlight), shortcuts and uninstall entry as a user install.
    (An older version of this script copied files to Programs\Searchlight instead, which left
    a second, stale copy with its own Start menu shortcut.)

.EXAMPLE
    .\install.ps1
    .\install.ps1 -Setup dist\Searchlight-v0.1.13-Setup.exe
#>
param([string]$Setup = "")

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($Setup)) {
    $Setup = Get-ChildItem (Join-Path $repoRoot "dist") -Filter "Searchlight-v*-Setup.exe" |
        Sort-Object { [version]($_.Name -replace '^Searchlight-v(.+)-Setup\.exe$', '$1') } -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $Setup -or -not (Test-Path $Setup)) {
    throw "No installer found. Run scripts\release.ps1 first."
}

# No need to close the app first: Setup stops a running Searchlight itself (it ignores WM_CLOSE),
# waits for it to exit, installs, and starts it again in the background.

$log = Join-Path $env:TEMP "searchlight-setup.log"
Write-Host "==> Installing $(Split-Path $Setup -Leaf)" -ForegroundColor Cyan
# Not -Wait: it also waits for the app Setup relaunches, i.e. forever
$p = Start-Process $Setup -ArgumentList @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=$log") -PassThru
$p.WaitForExit()
if ($p.ExitCode -ne 0) { throw "Setup failed (exit $($p.ExitCode)); see $log" }

# Where Setup put it (an upgrade keeps the folder of the first install, e.g. Programs\BFI Search)
$entry = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*" -ErrorAction SilentlyContinue |
    Where-Object { $_.DisplayName -like "Searchlight*" } | Select-Object -First 1
$exe = Join-Path $entry.InstallLocation "Searchlight.App.exe"
Write-Host "==> Installed Searchlight $((Get-Item $exe).VersionInfo.ProductVersion)" -ForegroundColor Green
Write-Host "    Executable: $exe"
