# Puts the embedding model for search by meaning into the published app (app\models\multilingual-e5-small), so the
# installed app works without any setup. Runs at BUILD time on the developer machine; the app itself never downloads.
# Model: intfloat/multilingual-e5-small (MIT), ONNX export by Xenova, int8 quantized (~118 MB) + tokenizer.json.
# The files are pinned to one revision and checked by SHA-256; a verified copy is kept in -Cache so later builds are offline.
param(
    [Parameter(Mandatory)] [string] $Destination,   # e.g. artifacts\publish\app\models\multilingual-e5-small
    [Parameter(Mandatory)] [string] $Cache          # e.g. .cache\models\multilingual-e5-small
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is many times slower with the progress bar

$Repo = 'Xenova/multilingual-e5-small'
$Revision = '761b726dd34fb83930e26aab4e9ac3899aa1fa78'
$Files = @(
    @{ Path = 'onnx/model_quantized.onnx'; Sha256 = 'f80102d3f2a1229f387d3c81909990d8945513e347b0eab049f7de3c6f98c193' },
    @{ Path = 'tokenizer.json';            Sha256 = '0b44a9d7b51c3c62626640cda0e2c2f70fdacdc25bbbd68038369d14ebdf4c39' }
)

# .NET instead of Get-FileHash: that cmdlet is missing when Windows PowerShell inherits PowerShell 7's module path.
function Get-Sha256([string] $Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($Path)
    try { ([BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-', '').ToLowerInvariant() } finally { $stream.Dispose(); $sha.Dispose() }
}

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
foreach ($f in $Files) {
    $cached = Join-Path $Cache ($f.Path -replace '/', '\')
    if (-not (Test-Path -LiteralPath $cached) -or (Get-Sha256 $cached) -ne $f.Sha256) {
        New-Item -ItemType Directory -Force -Path (Split-Path $cached) | Out-Null
        $url = "https://huggingface.co/$Repo/resolve/$Revision/$($f.Path)"
        Write-Host "    downloading $($f.Path) ($Repo@$($Revision.Substring(0, 8)))"
        $tmp = "$cached.part"
        Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing
        $hash = Get-Sha256 $tmp
        if ($hash -ne $f.Sha256) {
            Remove-Item -LiteralPath $tmp -Force
            Write-Host "[ERROR] $($f.Path): SHA-256 $hash, expected $($f.Sha256)"
            exit 1
        }
        Move-Item -LiteralPath $tmp -Destination $cached -Force
    }
    $dest = Join-Path $Destination ($f.Path -replace '/', '\')
    New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
    Copy-Item -LiteralPath $cached -Destination $dest -Force
}
$size = (Get-ChildItem -LiteralPath $Destination -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("    model ready: {0:N1} MB in {1}" -f $size, $Destination)
