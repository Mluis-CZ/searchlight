<#
.SYNOPSIS
    One-command release: test + publish, sign the exe, build the Inno Setup installer,
    sign the installer, and zip the portable build into dist\.

.DESCRIPTION
    Version comes from <Version> in src\Searchlight.App\Searchlight.App.csproj.

    Code signing (removes the SmartScreen "unknown publisher" warning) runs when a
    certificate is configured, otherwise it is skipped with a warning:
      -CertThumbprint <sha1>     certificate in CurrentUser\My or LocalMachine\My (incl. USB tokens)
      -PfxPath <file> -PfxPassword <secure>   a .pfx file
    or the same via env vars SEARCHLIGHT_SIGN_THUMBPRINT / SEARCHLIGHT_SIGN_PFX / SEARCHLIGHT_SIGN_PFX_PASSWORD.

.EXAMPLE
    .\scripts\release.ps1
    .\scripts\release.ps1 -CertThumbprint 0123ABCD...
    .\scripts\release.ps1 -CopyTo \\server\IT\Searchlight     # publish the update to all PCs
    .\scripts\release.ps1 -CompanyConfig D:\office\company.json  # organisation build with its own locations
#>
param(
    # Default: the publisher's own code-signing certificate (CurrentUser\My). The app installs only
    # updates signed with it (InstallerSignature.PublisherThumbprints), so releases are signed by default.
    [string]$CertThumbprint = $(if ($env:SEARCHLIGHT_SIGN_THUMBPRINT) { $env:SEARCHLIGHT_SIGN_THUMBPRINT } else { "7A7BE89A2C97FDD69BFAB4FBC299C63E881B9A89" }),
    [switch]$AllowUnsigned,
    [string]$PfxPath = $env:SEARCHLIGHT_SIGN_PFX,
    [SecureString]$PfxPassword,
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [string]$CopyTo = "",
    # Optional organisation defaults (locations, update folder) packed into this installer only.
    # Public releases leave it out, so no organisation's settings ever end up in them.
    [string]$CompanyConfig = "",
    # Also copy the installer under the former name BFISearch-vX.Y.Z-Setup.exe, which is the only
    # name that copies installed before the rename look for in the update folder
    [switch]$FormerNameCopy
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $repoRoot "artifacts\publish\win-x64"
$distDir = Join-Path $repoRoot "dist"
$iss = Join-Path $repoRoot "installer\Searchlight.Setup.iss"

if (-not $PfxPassword -and $env:SEARCHLIGHT_SIGN_PFX_PASSWORD) {
    $PfxPassword = ConvertTo-SecureString $env:SEARCHLIGHT_SIGN_PFX_PASSWORD -AsPlainText -Force
}

function Find-Tool([string]$name, [string[]]$candidates) {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($c in $candidates) {
        $hit = Get-ChildItem $c -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1
        if ($hit) { return $hit.FullName }
    }
    return $null
}

$signTool = Find-Tool "signtool.exe" @("${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe")
$iscc = Find-Tool "ISCC.exe" @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe")
if (-not $iscc) { throw "Inno Setup 6 (ISCC.exe) not found." }

$canSign = ($CertThumbprint -or $PfxPath) -and $signTool
if (($CertThumbprint -or $PfxPath) -and -not $signTool) {
    Write-Warning "A certificate is configured but signtool.exe was not found (install the Windows SDK). Skipping signing."
}
elseif (-not $canSign) {
    Write-Warning "No code-signing certificate configured: the installer will be UNSIGNED (SmartScreen will warn)."
}
if (-not $canSign -and -not $AllowUnsigned) {
    # Installed copies refuse unsigned updates, so an unsigned release would never install
    throw "Cannot sign (certificate $CertThumbprint or signtool missing). Fix that, or pass -AllowUnsigned for a local test build."
}

function Set-CodeSignature([string]$file) {
    if (-not $canSign) { return }
    $signArgs = @("sign", "/fd", "SHA256", "/tr", $TimestampUrl, "/td", "SHA256", "/d", "Searchlight")
    if ($CertThumbprint) {
        $signArgs += @("/sha1", $CertThumbprint)
    }
    else {
        $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($PfxPassword))
        $signArgs += @("/f", $PfxPath, "/p", $plain)
    }
    & $signTool @signArgs $file
    if ($LASTEXITCODE -ne 0) { throw "signtool failed for $file" }
    Write-Host "    signed: $(Split-Path $file -Leaf)" -ForegroundColor Green
}

# 1. Tests + publish (the publish script runs the full test suite first and throws on failure)
& (Join-Path $PSScriptRoot "publish-win-x64.ps1")

$version = (Get-Item (Join-Path $publishDir "Searchlight.App.exe")).VersionInfo.ProductVersion
Write-Host "==> Releasing Searchlight $version" -ForegroundColor Cyan

# 2. Sign the app exe before it is packed into the installer
Set-CodeSignature (Join-Path $publishDir "Searchlight.App.exe")

# 3. Installer
New-Item -ItemType Directory -Force $distDir | Out-Null
$bundledConfig = Join-Path $repoRoot "installer\company.json"
if ($CompanyConfig) {
    Copy-Item $CompanyConfig $bundledConfig -Force
}
elseif (Test-Path $bundledConfig) {
    throw "installer\company.json exists but -CompanyConfig was not given: remove it, or pass it explicitly."
}
try {
    & $iscc /Q $iss
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }
}
finally {
    if ($CompanyConfig) { Remove-Item $bundledConfig -Force -ErrorAction SilentlyContinue }
}
$setup = Join-Path $distDir "Searchlight-v$version-Setup.exe"
Set-CodeSignature $setup

# 4. Portable zip
$zip = Join-Path $distDir "Searchlight-v$version-win-x64.zip"
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zip -Force

Write-Host "==> Done:" -ForegroundColor Green
Get-Item $setup, $zip | ForEach-Object { "    {0}  ({1:N1} MB)" -f $_.Name, ($_.Length / 1MB) }

# 5. Optional: drop the installer in the IT update folder -> every PC is offered the update
if ($CopyTo) {
    Copy-Item $setup -Destination $CopyTo -Force
    if ($FormerNameCopy) {
        Copy-Item $setup -Destination (Join-Path $CopyTo "BFISearch-v$version-Setup.exe") -Force
    }
    Write-Host "==> Copied installer to update folder $CopyTo" -ForegroundColor Green
}
