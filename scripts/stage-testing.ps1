#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$pluginProj = Join-Path $repoRoot 'VisiGate\VisiGate.csproj'
$testProj = Join-Path $repoRoot 'VisiGate.Tests\VisiGate.Tests.csproj'
$releaseOut = Join-Path $repoRoot 'VisiGate\bin\x64\Release'
$packagedDir = Join-Path $releaseOut 'VisiGate'
$testingDir = Join-Path $repoRoot 'visigate.testing'

if (-not $SkipTests) {
    Write-Host '==> Running full VisiGate unit test suite (Release x64)...' -ForegroundColor Cyan
    # global.json (which selects the test runner) is only found from inside the repository
    Push-Location $repoRoot
    try {
        & dotnet test --project $testProj -c Release -p:Platform=x64
    }
    finally {
        Pop-Location
    }

    if ($LASTEXITCODE -ne 0) {
        throw "Unit tests failed with exit code $LASTEXITCODE. Aborting staging to visigate.testing."
    }
}

Write-Host '==> Building VisiGate plugin (Release x64)...' -ForegroundColor Cyan
& dotnet build $pluginProj -c Release -p:Platform=x64
if ($LASTEXITCODE -ne 0) {
    throw "Plugin build failed with exit code $LASTEXITCODE."
}

$requiredFiles = @('VisiGate.dll', 'VisiGate.json', 'VisiGate.deps.json')
foreach ($file in $requiredFiles) {
    $src = Join-Path $releaseOut $file
    if (-not (Test-Path $src)) {
        throw "Expected build artifact missing: $src"
    }
}

New-Item -ItemType Directory -Force -Path $testingDir | Out-Null

# Keep visigate.testing clean so Dalamud sees a single VisiGate.json + VisiGate.dll bundle
Get-ChildItem -Path $testingDir -Force | Remove-Item -Recurse -Force

$optionalFiles = @('VisiGate.pdb')
foreach ($file in ($requiredFiles + $optionalFiles)) {
    $src = Join-Path $releaseOut $file
    if (Test-Path $src) {
        Copy-Item -Path $src -Destination (Join-Path $testingDir $file) -Force
    }
}

$zipSrc = Join-Path $packagedDir 'latest.zip'
if (Test-Path $zipSrc) {
    Copy-Item -Path $zipSrc -Destination (Join-Path $testingDir 'latest.zip') -Force
}

$branch = (git -C $repoRoot rev-parse --abbrev-ref HEAD 2>$null)
$commit = (git -C $repoRoot rev-parse --short HEAD 2>$null)
$dirty = if (git -C $repoRoot status --porcelain 2>$null) { 'dirty' } else { 'clean' }
$buildInfo = @(
    'Plugin: VisiGate'
    'Channel: testing'
    'Configuration: Release|x64'
    "Git Branch: $branch"
    "Git Commit: $commit ($dirty)"
    "Staged At (UTC): $((Get-Date).ToUniversalTime().ToString('u'))"
)
Set-Content -Path (Join-Path $testingDir 'BUILD_INFO.txt') -Value $buildInfo -Encoding UTF8

$dllPath = Join-Path $testingDir 'VisiGate.dll'
Write-Host ''
Write-Host '==> Staged VisiGate into visigate.testing successfully!' -ForegroundColor Green
Write-Host "    Dalamud Dev Plugin DLL Path: $dllPath" -ForegroundColor Yellow
Get-ChildItem -Path $testingDir -File | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
