#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$MergeToMain,
    [string]$TagVersion
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$stageTestingScript = Join-Path $PSScriptRoot 'stage-testing.ps1'
$releaseOut = Join-Path $repoRoot 'VisiGate\bin\x64\Release'
$releasePkgDir = Join-Path $releaseOut 'VisiGate'
$releaseDir = Join-Path $repoRoot 'release'

function Invoke-Git {
    # $ErrorActionPreference does not stop on failing native commands, so check every exit code
    & git @args | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "git $($args -join ' ') failed with exit code $LASTEXITCODE."
    }
}

$tag = $null
if ($MergeToMain) {
    # Check everything that can be checked before the build and before touching any branch
    Push-Location $repoRoot
    try {
        $branch = git branch --show-current
        if ($branch -ne 'testing') {
            throw "-MergeToMain must be run from the testing branch (current: '$branch')."
        }

        if (git status --porcelain) {
            throw 'Working tree has uncommitted changes. Commit or stash before using -MergeToMain.'
        }

        if (-not [string]::IsNullOrWhiteSpace($TagVersion)) {
            $tag = if ($TagVersion.StartsWith('v')) { $TagVersion } else { "v$TagVersion" }
            Invoke-Git check-ref-format "refs/tags/$tag"
            git show-ref --verify --quiet "refs/tags/$tag"
            if ($LASTEXITCODE -eq 0) {
                throw "Tag $tag already exists."
            }
        }
    }
    finally {
        Pop-Location
    }
}

# Always re-verify full tests + Release x64 build before promoting to release/
& $stageTestingScript
if ($LASTEXITCODE -ne 0) {
    throw 'Testing stage failed; refusing to promote to release.'
}

$zipSrc = Join-Path $releasePkgDir 'latest.zip'
$manifestSrc = Join-Path $releasePkgDir 'VisiGate.json'
if (-not (Test-Path $zipSrc) -or -not (Test-Path $manifestSrc)) {
    throw "Expected Dalamud release package artifacts missing under $releasePkgDir."
}

New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
Get-ChildItem -Path $releaseDir -Force | Remove-Item -Recurse -Force

foreach ($file in @('VisiGate.dll', 'VisiGate.json', 'VisiGate.deps.json')) {
    $src = Join-Path $releaseOut $file
    if (Test-Path $src) {
        Copy-Item -Path $src -Destination (Join-Path $releaseDir $file) -Force
    }
}
Copy-Item -Path $zipSrc -Destination (Join-Path $releaseDir 'latest.zip') -Force

Write-Host ''
Write-Host '==> Promoted verified VisiGate build to release/!' -ForegroundColor Green
Write-Host "    Release Output: $releaseDir" -ForegroundColor Yellow
Get-ChildItem -Path $releaseDir -File | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize

if ($MergeToMain) {
    Push-Location $repoRoot
    $completed = $false
    try {
        Write-Host '==> Merging testing into main...' -ForegroundColor Cyan
        Invoke-Git checkout main

        git merge --ff-only testing
        if ($LASTEXITCODE -ne 0) {
            git merge --no-ff testing -m 'chore(release): merge testing into main'
            if ($LASTEXITCODE -ne 0) {
                git rev-parse --quiet --verify MERGE_HEAD | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    Invoke-Git merge --abort
                }
                throw 'Merging testing into main failed. main is unchanged and no tag was created. Merge main into testing first, then retry.'
            }
        }

        git merge-base --is-ancestor testing HEAD
        if ($LASTEXITCODE -ne 0) {
            throw 'main does not contain testing after the merge; refusing to tag.'
        }

        if ($tag) {
            Invoke-Git tag -a $tag -m "Release $tag"
            Write-Host "==> Created git tag $tag on main. Push with: git push origin main testing $tag" -ForegroundColor Green
        }

        $completed = $true
    }
    finally {
        if (-not $completed) {
            git checkout testing
        }
        Pop-Location
    }
}
