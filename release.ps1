<#
.SYNOPSIS
  Cut a new SSDWatch release: bump version, test, commit, tag, push. GitHub Actions does the rest.

.EXAMPLE
  ./release.ps1                 # asks which number to bump (patch / minor / major / custom)
  ./release.ps1 -Bump patch     # no prompt: 1.0.2 -> 1.0.3
  ./release.ps1 -Bump minor     # 1.0.2 -> 1.1.0
  ./release.ps1 -Version 2.0.0  # explicit version
  ./release.ps1 -DryRun         # show what would happen, change nothing
  ./release.ps1 -LocalOnly      # build the zip into ./artifacts, no git changes, no push
#>
param(
    [ValidateSet('patch', 'minor', 'major')][string]$Bump,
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
$parts = if ($latest) { $latest.Split('.') | ForEach-Object { [int]$_ } } else { @(1, 0, -1) }

function Get-Bumped([string]$kind) {
    switch ($kind) {
        'major' { return (($parts[0] + 1), 0, 0) -join '.' }
        'minor' { return ($parts[0], ($parts[1] + 1), 0) -join '.' }
        'patch' { return ($parts[0], $parts[1], ($parts[2] + 1)) -join '.' }
    }
}

if (-not $Version) {
    if (-not $PSBoundParameters.ContainsKey('Bump')) {
        # No -Version / -Bump given: ask which part of the version number to increase.
        Write-Host "Current version: $(if ($latest) { $latest } else { 'none (no tags yet)' })" -ForegroundColor Cyan
        Write-Host "  [1] patch  -> $(Get-Bumped 'patch')   (bug fixes, small tweaks)"
        Write-Host "  [2] minor  -> $(Get-Bumped 'minor')   (new features)"
        Write-Host "  [3] major  -> $(Get-Bumped 'major')   (big or breaking changes)"
        Write-Host "  [4] custom (type your own, e.g. 2.0.0-beta.1)"
        $choice = Read-Host 'Which number do you want to bump? [1-4, Enter = 1]'
        switch ($choice.Trim()) {
            ''  { $Bump = 'patch' }
            '1' { $Bump = 'patch' }
            '2' { $Bump = 'minor' }
            '3' { $Bump = 'major' }
            '4' { $Version = (Read-Host 'Version').Trim().TrimStart('v') }
            default { throw "Invalid choice '$choice'." }
        }
    }
    if (-not $Version) { $Version = Get-Bumped $Bump }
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
