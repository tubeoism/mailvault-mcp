<#
.SYNOPSIS
  Mail Vault CLI release helper: computes the next SemVer from Conventional Commits, updates VERSION and CHANGELOG.md,
  commits and creates an annotated tag vX.Y.Z.

.DESCRIPTION
  Bump rules (commits since the last vX.Y.Z tag):
    "BREAKING CHANGE" in a body or "type!:" in a subject -> major (minor while the version is 0.x)
    feat:                                                   -> minor
    any other commit (fix:, perf:, refactor:, docs:, ...)  -> patch
  First release: when no vX.Y.Z tag exists yet, the version already in VERSION is released as-is (no bump).
  Every build between releases is numbered automatically by Directory.Build.targets, e.g. 0.2.0-dev.5+abc1234.

.EXAMPLE
  .\release.bat               # auto bump from commit messages
  .\release.bat minor         # force a minor bump
  .\release.bat auto -DryRun  # show what would happen
#>
param(
    [ValidateSet('auto', 'patch', 'minor', 'major')]
    [string]$Bump = 'auto',
    [switch]$DryRun,
    [switch]$NoTag
)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)

function Invoke-GitQuiet([string[]]$GitArgs) {
    $ErrorActionPreference = 'Continue'   # Windows PowerShell 5.1 turns native stderr into errors otherwise
    $out = & git.exe @GitArgs 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    return $out
}

if (-not $DryRun -and (Invoke-GitQuiet @('status', '--porcelain'))) {
    throw 'Working tree has uncommitted changes. Commit or stash them before releasing.'
}

$current = [IO.File]::ReadAllText((Join-Path $PWD 'VERSION')).Trim()
if ($current -notmatch '^(\d+)\.(\d+)\.(\d+)$') { throw "VERSION must be x.y.z (found '$current')." }
[int]$maj = $Matches[1]; [int]$min = $Matches[2]; [int]$pat = $Matches[3]

$lastTag = Invoke-GitQuiet @('describe', '--tags', '--match', 'v[0-9]*', '--abbrev=0')
$range = if ($lastTag) { "$lastTag..HEAD" } else { 'HEAD' }
$RS = [string][char]0x1e; $US = [string][char]0x1f
$raw = Invoke-GitQuiet @('log', $range, '--no-merges', '--format=%H%x1f%s%x1f%b%x1e')
$commits = @()
if ($raw) {
    foreach ($entry in (($raw -join "`n").Split($RS))) {
        $parts = $entry.Trim().Split($US)
        if ($parts.Count -ge 2 -and $parts[1] -and $parts[1] -notmatch '^chore\(release\)') {
            $commits += [pscustomobject]@{ Hash = $parts[0].Substring(0, 7); Subject = $parts[1].Trim(); Body = ($parts[2] | Out-String).Trim() }
        }
    }
}

if (-not $lastTag) {
    $next = $current
    $reason = 'first release (no vX.Y.Z tag yet) — releasing VERSION as-is'
} else {
    if ($commits.Count -eq 0) { Write-Host "Nothing to release: no commits since $lastTag."; exit 0 }
    $kind = $Bump
    if ($kind -eq 'auto') {
        $breaking = $commits | Where-Object { $_.Subject -match '^\w+(\([^)]*\))?!:' -or $_.Body -match 'BREAKING[ -]CHANGE' }
        $feature = $commits | Where-Object { $_.Subject -match '^feat(\([^)]*\))?!?:' }
        $kind = if ($breaking) { if ($maj -eq 0) { 'minor' } else { 'major' } } elseif ($feature) { 'minor' } else { 'patch' }
    }
    switch ($kind) {
        'major' { $maj++; $min = 0; $pat = 0 }
        'minor' { $min++; $pat = 0 }
        'patch' { $pat++ }
    }
    $next = "$maj.$min.$pat"
    $reason = "$kind bump from $($commits.Count) commit(s) since $lastTag"
}

Write-Host "Mail Vault CLI: $current -> $next ($reason)"

# ---- CHANGELOG.md section ----
$groups = [ordered]@{ 'Features' = @(); 'Fixes' = @(); 'Other changes' = @() }
foreach ($c in $commits) {
    $text = $c.Subject -replace '^\w+(\([^)]*\))?!?:\s*', ''
    $line = '- ' + $text + ' (' + $c.Hash + ')'
    if ($c.Subject -match '^feat') { $groups['Features'] += $line }
    elseif ($c.Subject -match '^fix') { $groups['Fixes'] += $line }
    else { $groups['Other changes'] += $line }
}
$section = @("## v$next — $(Get-Date -Format 'yyyy-MM-dd')", '')
foreach ($k in $groups.Keys) { if ($groups[$k].Count) { $section += "### $k"; $section += $groups[$k]; $section += '' } }
if ($commits.Count -eq 0) { $section += '- Initial release.'; $section += '' }

if ($DryRun) { Write-Host ''; $section | ForEach-Object { Write-Host $_ }; exit 0 }

$utf8 = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText((Join-Path $PWD 'VERSION'), "$next`n", $utf8)
$header = "# Changelog`n`nAll notable changes to Mail Vault CLI. Versions follow SemVer; this file is updated by release.bat.`n"
$existing = if (Test-Path CHANGELOG.md) { [IO.File]::ReadAllText((Join-Path $PWD 'CHANGELOG.md')) -replace '(?s)^# Changelog.*?\n(?=## |\z)', '' } else { '' }
[IO.File]::WriteAllText((Join-Path $PWD 'CHANGELOG.md'), ($header + "`n" + ($section -join "`n") + "`n" + $existing).TrimEnd() + "`n", $utf8)

& git.exe add VERSION CHANGELOG.md
& git.exe commit -q -m "chore(release): v$next"
if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
if (-not $NoTag) {
    & git.exe tag -a "v$next" -m "Mail Vault CLI v$next"
    if ($LASTEXITCODE -ne 0) { throw 'git tag failed.' }
}
Write-Host "Released v$next. Run build.bat to produce the installer. Push with: git push --follow-tags"
