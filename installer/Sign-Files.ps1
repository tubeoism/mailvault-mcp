<#
  Authenticode-signs the app executables and the installer when a code-signing certificate is configured; otherwise it
  says so and does nothing (an unsigned build still works, but SmartScreen and some antivirus products trust it less).

  Certificate, by environment variable (first one set wins):
    MAILVAULT_SIGN_THUMBPRINT   SHA-1 thumbprint of a certificate in the current user's or machine's "My" store
                                (also how a hardware token / cloud HSM certificate is usually exposed)
    MAILVAULT_SIGN_PFX          path to a .pfx file, with MAILVAULT_SIGN_PFX_PASSWORD
  Optional: MAILVAULT_SIGN_TIMESTAMP (RFC 3161 server; default http://timestamp.digicert.com). Only file hashes are sent.
    The default is http on purpose: DigiCert does not answer on https (port 443), and signing would fail. The answer is
    itself signed by the timestamp authority and checked by signtool, so it cannot be changed on the way.
  signtool.exe comes from the Windows SDK (found automatically) or SIGNTOOL=full\path\to\signtool.exe.

  -OwnOnly is how vpk calls it (build.bat, --signTemplate) for every executable file of the package: only our files and the
  ones Velopack makes (setup, updater, launcher stub) are signed, once. Libraries of others ship exactly as published.
#>
param(
    [Parameter(Mandatory = $true)][string[]] $Files,
    [switch] $OwnOnly
)

$ErrorActionPreference = 'Stop'
$thumb = $env:MAILVAULT_SIGN_THUMBPRINT
$pfx = $env:MAILVAULT_SIGN_PFX
if (-not $thumb -and -not $pfx) {
    Write-Host "    not signed (set MAILVAULT_SIGN_THUMBPRINT or MAILVAULT_SIGN_PFX to sign)"
    exit 0
}

# "powershell -File" passes "a","b" as the single string a,b
$Files = @($Files | ForEach-Object { if (Test-Path -LiteralPath $_) { $_ } else { $_ -split ',' } })
if ($OwnOnly) {
    $Files = @($Files | Where-Object {
        [IO.Path]::GetFileName($_) -match '^(mailvault.*|Update|Squirrel|Setup|.*-Setup|.*ExecutionStub)\.(exe|dll)$' -and
        (Get-AuthenticodeSignature -LiteralPath $_).Status -eq 'NotSigned' })
    if ($Files.Count -eq 0) { exit 0 }
}

$signtool = $env:SIGNTOOL
if (-not $signtool) {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $signtool = Get-ChildItem -Path $kits -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $signtool -or -not (Test-Path -LiteralPath $signtool)) {
    Write-Host "[ERROR] signtool.exe not found: install the Windows SDK signing tools or set SIGNTOOL."
    exit 1
}

$timestamp = if ($env:MAILVAULT_SIGN_TIMESTAMP) { $env:MAILVAULT_SIGN_TIMESTAMP } else { 'http://timestamp.digicert.com' }
$signArgs = @('sign', '/fd', 'sha256', '/tr', $timestamp, '/td', 'sha256')
if ($thumb) { $signArgs += @('/sha1', $thumb) }
else {
    if (-not (Test-Path -LiteralPath $pfx)) { Write-Host "[ERROR] MAILVAULT_SIGN_PFX not found: $pfx"; exit 1 }
    $signArgs += @('/f', $pfx)
    if ($env:MAILVAULT_SIGN_PFX_PASSWORD) { $signArgs += @('/p', $env:MAILVAULT_SIGN_PFX_PASSWORD) }
}

foreach ($f in $Files) {
    if (-not (Test-Path -LiteralPath $f)) { Write-Host "[ERROR] nothing to sign at $f"; exit 1 }
    & $signtool @signArgs $f | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Host "[ERROR] signing failed: $f"; exit 1 }
    Write-Host "    signed $([IO.Path]::GetFileName($f))"
}
