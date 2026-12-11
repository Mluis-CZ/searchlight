<#
.SYNOPSIS
    Builds and packages a self-contained Windows x64 release of Searchlight (.NET 10 + WinUI 3).
#>
param(
    [string]$Configuration = "Release",
    [string]$OutputDir = "artifacts\publish\win-x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    Write-Host "==> Running Searchlight test suite..." -ForegroundColor Cyan
    dotnet test Searchlight.sln -c $Configuration
    # ErrorActionPreference doesn't cover native exes — never ship a build with failing tests
    if ($LASTEXITCODE -ne 0) { throw "Tests failed (exit $LASTEXITCODE) - release aborted." }

    # Start from an empty folder: the installer packs everything in it, so files left by an
    # earlier publish (e.g. a renamed exe) would be shipped again
    if (Test-Path $OutputDir) { Remove-Item $OutputDir -Recurse -Force }

    Write-Host "==> Publishing self-contained win-x64 release to $OutputDir..." -ForegroundColor Cyan
    dotnet publish src\Searchlight.App\Searchlight.App.csproj `
        -c $Configuration `
        -r win-x64 `
        -p:Platform=x64 `
        --self-contained true `
        -o $OutputDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }

    Write-Host "==> Searchlight published successfully to: $(Resolve-Path $OutputDir)" -ForegroundColor Green
}
finally {
    Pop-Location
}
