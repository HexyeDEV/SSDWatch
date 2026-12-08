<#
.SYNOPSIS
  Cut a new SSDWatch release: bump version, test, commit, tag, push. GitHub Actions does the rest.

.EXAMPLE
  ./release.ps1                 # next patch version  (1.0.2 -> 1.0.3)
  ./release.ps1 -Bump minor     # 1.0.2 -> 1.1.0
  ./release.ps1 -Version 2.0.0  # explicit version
  ./release.ps1 -DryRun         # show what would happen, change nothing
  ./release.ps1 -LocalOnly      # build the zip into ./artifacts, no git changes, no push
#>
param(
    [ValidateSet('patch', 'minor', 'major')][string]$Bump = 'patch',
    [string]$Version,
    [switch]$DryRun,
    [switch]$LocalOnly,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$csproj = 'SSDWatch/SSDWatch.csproj'

function Run([string]$cmd) {
    Write-Host "> $cmd" -ForegroundColor DarkGray
    if (-not $DryRun) { Invoke-Expression $cmd; if ($LASTEXITCODE) { throw "Command failed: $cmd" } }
}

# ---- work out the version -------------------------------------------------
$latest = (git tag --list --sort=-v:refname | Where-Object { $_ -match '^\d+\.\d+\.\d+$' } | Select-Object -First 1)
if (-not $Version) {
    if (-not $latest) { $Version = '1.0.0' }
    else {
        $p = $latest.Split('.') | ForEach-Object { [int]$_ }
        switch ($Bump) {
            'major' { $p = @(($p[0] + 1), 0, 0) }
            'minor' { $p = @($p[0], ($p[1] + 1), 0) }
            'patch' { $p = @($p[0], $p[1], ($p[2] + 1)) }
        }
        $Version = $p -join '.'
    }
}
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$') { throw "Invalid version '$Version' (expected e.g. 1.2.3 or 1.2.3-beta.1)." }
Write-Host "Releasing $Version (previous: $(if ($latest) { $latest } else { 'none' }))" -ForegroundColor Cyan

# ---- local build only -----------------------------------------------------
if ($LocalOnly) {
    $out = "artifacts/publish-$Version"
    Run "dotnet publish $csproj -c Release -p:Version=$Version -o $out"
    if (-not $DryRun) {
        New-Item -ItemType Directory -Force artifacts | Out-Null
        Compress-Archive -Path "$out/*" -DestinationPath "artifacts/SSDWatch-$Version.zip" -Force
        Write-Host "Created artifacts/SSDWatch-$Version.zip" -ForegroundColor Green
    }
    return
}

# ---- safety checks --------------------------------------------------------
if (git status --porcelain) { throw 'Working tree has uncommitted changes. Commit or stash them first.' }
$branch = git rev-parse --abbrev-ref HEAD
if ($branch -ne 'master') { throw "You are on '$branch'. Releases are cut from master." }
git fetch origin --tags --quiet
if (git tag --list $Version) { throw "Tag $Version already exists." }
if ((git rev-list --count HEAD..origin/master) -gt 0) { throw 'master is behind origin/master. Pull first.' }

# ---- test, bump, tag, push ------------------------------------------------
if (-not $SkipTests) { Run 'dotnet run --project SSDWatch.Tests -c Release' }

$xml = Get-Content $csproj -Raw
if ($xml -match '<Version>[^<]*</Version>') { $xml = $xml -replace '<Version>[^<]*</Version>', "<Version>$Version</Version>" }
else { $xml = $xml -replace '(<OutputType>WinExe</OutputType>)', "`$1`r`n    <Version>$Version</Version>" }
if (-not $DryRun) { [IO.File]::WriteAllText((Resolve-Path $csproj), $xml, (New-Object Text.UTF8Encoding($false))) }

Run "git add $csproj"
Run "git commit -m 'Release $Version'"
Run "git tag $Version"
Run 'git push origin master'
Run "git push origin $Version"

Write-Host "`nTag $Version pushed. Watch the build: https://github.com/HexyeDEV/SSDWatch/actions" -ForegroundColor Green
