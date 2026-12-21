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

if (-not $env:GITHUB_TOKEN) { throw 'Set GITHUB_TOKEN to a token that can write releases of this repository.' }
$velo = Join-Path $PWD 'artifacts\velopack'
if (-not (Test-Path (Join-Path $velo 'releases.win.json'))) { throw "No packages in $velo: run build.bat first." }

$version = [IO.File]::ReadAllText((Join-Path $PWD 'VERSION')).Trim()
$tag = "v$version"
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
