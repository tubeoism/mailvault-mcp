<#
.SYNOPSIS
  Uploads the Velopack packages built by build.bat (artifacts\velopack) to a GitHub release, so installed copies can
  update themselves.

.DESCRIPTION
  Order: release.bat (VERSION, CHANGELOG, tag vX.Y.Z) -> git push --follow-tags -> build.bat -> this script.
  The release is created as a DRAFT unless -Publish is given: installed copies only see a published release, so a draft
  can be checked (assets, notes) on GitHub before anyone gets it.
    -Beta     marks the release as a pre-release: only copies on the Beta channel take it.
    -Publish  publishes immediately instead of leaving a draft.
  Needs a GitHub token with write access to the repository's releases in GITHUB_TOKEN (never stored in the repo).

.EXAMPLE
  $env:GITHUB_TOKEN = '<token>'; .\scripts\publish-release.ps1 -Beta
#>
param(
    [switch]$Beta,
    [switch]$Publish,
    [string]$RepoUrl = 'https://github.com/tubeoism/mailvault-mcp'
)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)

$velo = Join-Path $PWD 'artifacts\velopack'
$feed = Join-Path $velo 'releases.win.json'
if (-not (Test-Path $feed)) { throw "No packages in ${velo}: run build.bat first." }

$version = [IO.File]::ReadAllText((Join-Path $PWD 'VERSION')).Trim()
$tag = "v$version"

# Installed copies take whatever the feed offers: packages left from a dev build, or from another version, must not go out as $tag.
if (@(& git tag --points-at HEAD) -notcontains $tag) { throw "HEAD is not ${tag}: check out the release tag, run build.bat, then upload." }
$full = @(([IO.File]::ReadAllText($feed) | ConvertFrom-Json).Assets | Where-Object { $_.Type -eq 'Full' } | ForEach-Object { [string]$_.Version })
if ($full -notcontains $version) { throw "The packages in $velo are $($full -join ', '), not ${version}: run build.bat on $tag." }
# "1.2.3-dev.4" sorts below 1.2.3, so only the numbers in front decide
$higher = @($full | Where-Object { [version]($_ -split '[-+]')[0] -gt [version]$version })
if ($higher.Count -gt 0) { throw "$velo also holds a higher version ($($higher -join ', ')): delete the folder and run build.bat again." }

if (-not $env:GITHUB_TOKEN) { throw 'Set GITHUB_TOKEN to a token that can write releases of this repository.' }
$name = if ($Beta) { "Mail Vault MCP $tag (Beta)" } else { "Mail Vault MCP $tag" }

$vpkArgs = @('vpk', 'upload', 'github', '--repoUrl', $RepoUrl, '--token', $env:GITHUB_TOKEN, '--outputDir', $velo,
             '--tag', $tag, '--releaseName', $name)
if ($Beta) { $vpkArgs += '--pre' }
if ($Publish) { $vpkArgs += '--publish' }

Write-Host "Uploading $velo to $RepoUrl as $name ($(if ($Publish) { 'published' } else { 'draft' }))"
& dotnet tool restore | Out-Null
& dotnet @vpkArgs
if ($LASTEXITCODE -ne 0) { throw "vpk upload failed (exit code $LASTEXITCODE)." }
if (-not $Publish) { Write-Host 'Draft created: check it on GitHub, then publish it there to make it available to installed copies.' }
