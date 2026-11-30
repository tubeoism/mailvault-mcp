# Merges the CLI publish output into the desktop one so both executables share one copy of the libraries
# (Core, MimeKit, OpenXml, PdfPig, onnxruntime, SQLite...): ~60 MB installed instead of ~165 MB for two single files.
# A file present in both outputs must be identical in version (DLLs) or content (anything else); otherwise one app
# would run against a library it was not built with, so the build fails instead of overwriting.
param(
    [Parameter(Mandatory)] [string] $Target,   # desktop publish folder (receives the CLI files)
    [Parameter(Mandatory)] [string] $Source    # CLI publish folder
)
$ErrorActionPreference = 'Stop'
# .NET instead of Get-FileHash: that cmdlet is missing when Windows PowerShell inherits PowerShell 7's module path.
function Get-Sha256([string] $Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($Path)
    try { [BitConverter]::ToString($sha.ComputeHash($stream)) } finally { $stream.Dispose(); $sha.Dispose() }
}
# Absolute, without a trailing separator: relative paths are cut from $file.FullName below.
# (Resolved against the PowerShell location, not the process directory as [IO.Path]::GetFullPath would.)
$Target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Target).TrimEnd('\', '/')
$Source = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Source).TrimEnd('\', '/')
$conflicts = @()
$copied = 0
foreach ($file in Get-ChildItem -LiteralPath $Source -Recurse -File) {
    $rel = $file.FullName.Substring($Source.Length + 1)
    $dest = Join-Path $Target $rel
    if (Test-Path -LiteralPath $dest) {
        if ($file.Extension -eq '.dll') {
            $a = [Diagnostics.FileVersionInfo]::GetVersionInfo($dest).FileVersion
            $b = [Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName).FileVersion
            if ($a -ne $b) { $conflicts += "$rel ($a vs $b)" }
            # No version resource (some native DLLs): equal empty versions prove nothing, compare the content.
            elseif ([string]::IsNullOrWhiteSpace($a) -and (Get-Sha256 $dest) -ne (Get-Sha256 $file.FullName)) {
                $conflicts += "$rel (no file version, content differs)"
            }
        }
        elseif ((Get-Sha256 $dest) -ne (Get-Sha256 $file.FullName)) {
            $conflicts += "$rel (content differs)"
        }
        continue
    }
    New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
    Copy-Item -LiteralPath $file.FullName -Destination $dest
    $copied++
}
if ($conflicts.Count -gt 0) {
    Write-Host "[ERROR] The desktop app and the CLI publish different versions of:"
    $conflicts | ForEach-Object { Write-Host "    $_" }
    Write-Host "        Align the package versions (Directory.Packages.props) and build again."
    exit 1
}
$size = (Get-ChildItem -LiteralPath $Target -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("    merged {0} CLI file(s); {1:N1} MB in {2}" -f $copied, $size, $Target)
