<#
  Renders the app icon from assets\icon\mailvault.svg (the single source) into:
    assets\icon\MailVault.ico          16-256 px, PNG frames (used by both .exe files and Setup.exe)
    assets\icon\png\mailvault-<n>.png   preview frames
    installer\wizard\WizardSmall-*.bmp  Inno Setup header image (100/150/200 % DPI)
    installer\wizard\WizardLarge-*.bmp  Inno Setup welcome/finish side image (100/150/200 % DPI)
  Uses WPF (PresentationCore) only - no external tools, nothing downloaded. SVG path "d" data is the same mini-language
  as WPF Geometry, so a small subset of SVG is supported: rect (x y width height rx), circle, path (d), fill, stroke,
  stroke-width, stroke-linejoin and linearGradient (bounding-box fractions).
  Run:  powershell -NoProfile -STA -File installer\Build-Icon.ps1
  The outputs are committed; run this again only after editing the SVG.
#>
[CmdletBinding()]
param(
    [string]$Svg
)
$ErrorActionPreference = 'Stop'
if (-not $Svg) { $Svg = Join-Path $PSScriptRoot '..\assets\icon\mailvault.svg' }
Add-Type -AssemblyName PresentationCore, WindowsBase

$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$iconDir = Join-Path $root 'assets\icon'
$pngDir = Join-Path $iconDir 'png'
$wizardDir = Join-Path $PSScriptRoot 'wizard'
New-Item -ItemType Directory -Force $pngDir, $wizardDir | Out-Null

[xml]$doc = Get-Content -Raw -Encoding UTF8 (Resolve-Path $Svg)
$ns = New-Object System.Xml.XmlNamespaceManager $doc.NameTable
$ns.AddNamespace('s', 'http://www.w3.org/2000/svg')
$viewBox = ($doc.DocumentElement.GetAttribute('viewBox') -split '\s+') | ForEach-Object { [double]$_ }
$inv = [Globalization.CultureInfo]::InvariantCulture
function Num([string]$v, [double]$default = 0) { if ([string]::IsNullOrEmpty($v)) { $default } else { [double]::Parse($v, $inv) } }
function Color([string]$hex) { [Windows.Media.ColorConverter]::ConvertFromString($hex) }

# --- gradients
$gradients = @{}
foreach ($g in $doc.SelectNodes('//s:linearGradient', $ns)) {
    $brush = New-Object Windows.Media.LinearGradientBrush
    $brush.StartPoint = New-Object Windows.Point (Num $g.GetAttribute('x1') 0), (Num $g.GetAttribute('y1') 0)
    $brush.EndPoint = New-Object Windows.Point (Num $g.GetAttribute('x2') 1), (Num $g.GetAttribute('y2') 0)
    foreach ($stop in $g.SelectNodes('s:stop', $ns)) {
        $brush.GradientStops.Add((New-Object Windows.Media.GradientStop (Color $stop.GetAttribute('stop-color')), (Num $stop.GetAttribute('offset'))))
    }
    $brush.Freeze()
    $gradients[$g.GetAttribute('id')] = $brush
}
function Paint([string]$v) {
    if ([string]::IsNullOrEmpty($v) -or $v -eq 'none') { return $null }
    if ($v -match '^url\(#(.+)\)$') { return $gradients[$Matches[1]] }
    $b = New-Object Windows.Media.SolidColorBrush (Color $v); $b.Freeze(); $b
}

# --- shapes -> one DrawingGroup in viewBox units
$drawing = New-Object Windows.Media.DrawingGroup
$unsupported = $doc.DocumentElement.SelectNodes('s:g|s:ellipse|s:line|s:polyline|s:polygon|s:text|s:use|s:image', $ns)
if ($unsupported.Count -gt 0) {
    throw "Unsupported SVG element(s) at the top level: $(($unsupported | ForEach-Object LocalName | Sort-Object -Unique) -join ', '). Only rect, circle and path are drawn."
}
foreach ($el in $doc.DocumentElement.SelectNodes('s:rect|s:circle|s:path', $ns)) {
    switch ($el.LocalName) {
        'rect' {
            $r = Num $el.GetAttribute('rx')
            $rect = New-Object Windows.Rect (Num $el.GetAttribute('x')), (Num $el.GetAttribute('y')), (Num $el.GetAttribute('width')), (Num $el.GetAttribute('height'))
            $geo = New-Object Windows.Media.RectangleGeometry $rect, $r, $r
        }
        'circle' {
            $r = Num $el.GetAttribute('r')
            $geo = New-Object Windows.Media.EllipseGeometry (New-Object Windows.Point (Num $el.GetAttribute('cx')), (Num $el.GetAttribute('cy'))), $r, $r
        }
        'path' {
            # WPF path markup defaults to EvenOdd ("F0"); SVG's default fill-rule is nonzero ("F1").
            $rule = if ($el.GetAttribute('fill-rule') -eq 'evenodd') { 'F0 ' } else { 'F1 ' }
            $geo = [Windows.Media.Geometry]::Parse($rule + $el.GetAttribute('d'))
        }
    }
    $fillAttr = $el.GetAttribute('fill'); if (-not $el.HasAttribute('fill')) { $fillAttr = '#000000' }
    $pen = $null
    $strokeBrush = Paint $el.GetAttribute('stroke')
    if ($strokeBrush) {
        $pen = New-Object Windows.Media.Pen $strokeBrush, (Num $el.GetAttribute('stroke-width') 1)
        if ($el.GetAttribute('stroke-linejoin') -eq 'round') {
            $pen.LineJoin = 'Round'; $pen.StartLineCap = 'Round'; $pen.EndLineCap = 'Round'
        }
        $pen.Freeze()
    }
    $drawing.Children.Add((New-Object Windows.Media.GeometryDrawing (Paint $fillAttr), $pen, $geo))
}
$drawing.Freeze()

# --- rendering helpers
function Render([int]$w, [int]$h, [scriptblock]$paint) {
    $visual = New-Object Windows.Media.DrawingVisual
    $dc = $visual.RenderOpen()
    & $paint $dc
    $dc.Close()
    $bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap $w, $h, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($visual)
    $bmp.Freeze()
    $bmp
}
function DrawIcon($dc, [double]$x, [double]$y, [double]$size) {
    $dc.PushTransform((New-Object Windows.Media.TranslateTransform $x, $y))
    $dc.PushTransform((New-Object Windows.Media.ScaleTransform ($size / $viewBox[2]), ($size / $viewBox[3])))
    $dc.PushTransform((New-Object Windows.Media.TranslateTransform (-$viewBox[0]), (-$viewBox[1])))
    $dc.DrawDrawing($drawing)
    $dc.Pop(); $dc.Pop(); $dc.Pop()
}
function EncodeBytes($encoder, $bmp) {
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object IO.MemoryStream
    $encoder.Save($ms)
    , $ms.ToArray()   # the comma keeps byte[] (PowerShell would unroll it into object[])
}
function SaveBmp($bmp, [string]$path) {
    # 24-bit BMP (Inno Setup wizard images have no alpha)
    $rgb = New-Object Windows.Media.Imaging.FormatConvertedBitmap $bmp, ([Windows.Media.PixelFormats]::Bgr24), $null, 0
    [IO.File]::WriteAllBytes($path, (EncodeBytes (New-Object Windows.Media.Imaging.BmpBitmapEncoder) $rgb))
}

# --- .ico with PNG frames
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$frames = foreach ($s in $sizes) {
    $bmp = Render $s $s { param($dc) DrawIcon $dc 0 0 $s }
    $png = EncodeBytes (New-Object Windows.Media.Imaging.PngBitmapEncoder) $bmp
    [IO.File]::WriteAllBytes((Join-Path $pngDir "mailvault-$s.png"), $png)
    , @($s, $png)
}
$ico = New-Object IO.MemoryStream
$wr = New-Object IO.BinaryWriter $ico
$wr.Write([uint16]0); $wr.Write([uint16]1); $wr.Write([uint16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $s = $f[0]; $len = $f[1].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $wr.Write([byte]$dim); $wr.Write([byte]$dim); $wr.Write([byte]0); $wr.Write([byte]0)
    $wr.Write([uint16]1); $wr.Write([uint16]32); $wr.Write([uint32]$len); $wr.Write([uint32]$offset)
    $offset += $len
}
foreach ($f in $frames) { $wr.Write([byte[]]$f[1]) }
$wr.Flush()
[IO.File]::WriteAllBytes((Join-Path $iconDir 'MailVault.ico'), $ico.ToArray())

# --- Inno Setup wizard bitmaps (100 / 150 / 200 % DPI sizes recommended by Inno Setup)
$white = [Windows.Media.Brushes]::White
foreach ($sz in @(@(55, 55), @(83, 80), @(110, 106))) {
    $w = $sz[0]; $h = $sz[1]
    $bmp = Render $w $h { param($dc)
        $dc.DrawRectangle($white, $null, (New-Object Windows.Rect 0, 0, $w, $h))
        $s = [Math]::Min($w, $h)
        DrawIcon $dc (($w - $s) / 2) (($h - $s) / 2) $s
    }
    SaveBmp $bmp (Join-Path $wizardDir "WizardSmall-${w}x$h.bmp")
}
$bg = $gradients['bg']
if (-not $bg) { throw "The SVG needs a linearGradient with id='bg' for the wizard side image." }
foreach ($sz in @(@(164, 314), @(246, 459), @(328, 604))) {
    $w = $sz[0]; $h = $sz[1]
    $bmp = Render $w $h { param($dc)
        $dc.DrawRectangle($bg, $null, (New-Object Windows.Rect 0, 0, $w, $h))
        # icon tile on the gradient, with a soft white plate so its own rounded edge stays visible
        $s = $w * 0.62
        $x = ($w - $s) / 2; $y = $h * 0.30 - $s / 2
        $plate = New-Object Windows.Media.SolidColorBrush ([Windows.Media.Color]::FromArgb(48, 255, 255, 255))
        $pad = $s * 0.06
        $dc.DrawRoundedRectangle($plate, $null, (New-Object Windows.Rect ($x - $pad), ($y - $pad), ($s + 2 * $pad), ($s + 2 * $pad)), ($s * 0.26), ($s * 0.26))
        DrawIcon $dc $x $y $s
    }
    SaveBmp $bmp (Join-Path $wizardDir "WizardLarge-${w}x$h.bmp")
}

Write-Host "Icon written: $(Join-Path $iconDir 'MailVault.ico') ($($frames.Count) sizes); wizard bitmaps in $wizardDir"
