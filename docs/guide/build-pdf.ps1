# In docs/guide/huong-dan-nguoi-moi.html ra PDF (A4) bằng Microsoft Edge headless.
# Dùng: powershell -ExecutionPolicy Bypass -File docs\guide\build-pdf.ps1
$ErrorActionPreference = 'Stop'

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$html = Join-Path $here 'huong-dan-nguoi-moi.html'
$pdf  = Join-Path $here 'huong-dan-nguoi-moi.pdf'

$edge = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $edge) { throw 'Microsoft Edge (msedge.exe) not found.' }

# Hồ sơ trình duyệt tạm để không đụng tới hồ sơ Edge của người dùng.
$profileDir = Join-Path ([IO.Path]::GetTempPath()) ("mailvault-pdf-" + [Guid]::NewGuid().ToString('N'))
try {
    $uri = ([Uri]$html).AbsoluteUri
    $edgeArgs = @('--headless', '--disable-gpu', '--no-first-run', "--user-data-dir=`"$profileDir`"",
              '--no-pdf-header-footer', "--print-to-pdf=`"$pdf`"", $uri)
    $p = Start-Process -FilePath $edge -ArgumentList $edgeArgs -Wait -PassThru -NoNewWindow
    if (-not (Test-Path $pdf)) { throw "Edge did not create the PDF (exit code $($p.ExitCode))." }
    Write-Host "Created $pdf ($([math]::Round((Get-Item $pdf).Length / 1KB)) KB)"
}
finally {
    Remove-Item -Recurse -Force $profileDir -ErrorAction SilentlyContinue
}
