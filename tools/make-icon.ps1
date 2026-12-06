# Renders the Floe app icon (vector, via WPF) at every standard Windows size and packs it into an .ico.
# Usage (Windows PowerShell 5.1, which runs STA as WPF requires):
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-icon.ps1
# Output: src\AppAudioClipper\Assets\Floe.ico (+ Floe-256.png preview)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root "src\AppAudioClipper\Assets"
New-Item -ItemType Directory -Force $assets | Out-Null

function New-Brush([string]$hex, [double]$opacity = 1.0) {
    $b = New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.ColorConverter]::ConvertFromString($hex))
    $b.Opacity = $opacity
    $b.Freeze()
    return $b
}

function Add-Bar($dc, $brush, [double]$x, [double]$width, [double]$height) {
    $r = New-Object System.Windows.Rect ($x, (128 - $height / 2), $width, $height)
    $dc.DrawRoundedRectangle($brush, $null, $r, $width / 2, $width / 2)
}

# Draws in a 256x256 design space; $simple drops detail that turns to mush below ~32 px.
function Get-IconBitmap([int]$size, [bool]$simple) {
    $dv = New-Object System.Windows.Media.DrawingVisual
    $dc = $dv.RenderOpen()
    $s = $size / 256.0
    $dc.PushTransform((New-Object System.Windows.Media.ScaleTransform ($s, $s)))

    # Tile: light ice-blue, lighter at the top
    $inset = if ($simple) { 4 } else { 10 }
    $tileRect = New-Object System.Windows.Rect ($inset, $inset, (256 - 2 * $inset), (256 - 2 * $inset))
    $radius = if ($simple) { 46 } else { 56 }
    $grad = New-Object System.Windows.Media.LinearGradientBrush
    $grad.StartPoint = New-Object System.Windows.Point (0, 0)
    $grad.EndPoint = New-Object System.Windows.Point (0.35, 1)
    $grad.GradientStops.Add((New-Object System.Windows.Media.GradientStop ([System.Windows.Media.ColorConverter]::ConvertFromString("#C4ECFF")), 0))
    $grad.GradientStops.Add((New-Object System.Windows.Media.GradientStop ([System.Windows.Media.ColorConverter]::ConvertFromString("#7CC8FF")), 0.5))
    $grad.GradientStops.Add((New-Object System.Windows.Media.GradientStop ([System.Windows.Media.ColorConverter]::ConvertFromString("#4C9DF5")), 1))
    $grad.Freeze()
    $tile = New-Object System.Windows.Media.RectangleGeometry ($tileRect, $radius, $radius)
    $dc.DrawGeometry($grad, $null, $tile)

    # Ice facets: a lighter plane top-left and a deeper one bottom-right
    if (-not $simple) {
        $dc.PushClip($tile)
        $light = [System.Windows.Media.Geometry]::Parse("M 0,0 L 256,0 L 256,40 L 0,170 Z")
        $dc.DrawGeometry((New-Brush "#FFFFFF" 0.16), $null, $light)
        $deep = [System.Windows.Media.Geometry]::Parse("M 256,150 L 256,256 L 120,256 Z")
        $dc.DrawGeometry((New-Brush "#0A2744" 0.10), $null, $deep)
        $dc.Pop()
        $edge = New-Object System.Windows.Media.Pen ((New-Brush "#FFFFFF" 0.45), 3)
        $e0 = $inset + 1.5
        $eSize = 253 - 2 * $inset
        $eRadius = $radius - 1.5
        $edgeRect = New-Object System.Windows.Rect ($e0, $e0, $eSize, $eSize)
        $dc.DrawRoundedRectangle($null, $edge, $edgeRect, $eRadius, $eRadius)
    }

    # Mark: a waveform whose last piece breaks away (deep navy reads on light blue even at 16 px)
    $ink = New-Brush "#0A2744"
    $drift = New-Brush "#0A2744" 0.55
    if ($simple) {
        Add-Bar $dc $ink 48 36 92
        Add-Bar $dc $ink 106 36 164
        $dc.PushTransform((New-Object System.Windows.Media.TranslateTransform (0, 14)))
        Add-Bar $dc $drift 176 36 96
        $dc.Pop()
    } else {
        Add-Bar $dc $ink 42 24 70
        Add-Bar $dc $ink 78 24 134
        Add-Bar $dc $ink 114 24 172
        $dc.PushTransform((New-Object System.Windows.Media.TranslateTransform (0, 12)))
        Add-Bar $dc $drift 162 24 112
        Add-Bar $dc $drift 198 24 58
        $dc.Pop()
    }

    $dc.Pop()
    $dc.Close()

    $rtb = New-Object System.Windows.Media.Imaging.RenderTargetBitmap ($size, $size, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($dv)
    return $rtb
}

function ConvertTo-Png($bitmap) {
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $ms = New-Object System.IO.MemoryStream
    $enc.Save($ms)
    return , $ms.ToArray()
}

# Classic 32-bit DIB icon frame (BITMAPINFOHEADER + bottom-up BGRA + AND mask): readable by everything
function ConvertTo-IconDib($bitmap, [int]$size) {
    $straight = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap ($bitmap, [System.Windows.Media.PixelFormats]::Bgra32, $null, 0)
    $stride = $size * 4
    $pixels = New-Object byte[] ($stride * $size)
    $straight.CopyPixels($pixels, $stride, 0)

    $maskStride = [int]([Math]::Ceiling($size / 32.0) * 4)
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter ($ms)
    $w.Write([uint32]40); $w.Write([int32]$size); $w.Write([int32]($size * 2))
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]0)
    $w.Write([uint32]($stride * $size + $maskStride * $size))
    $w.Write([int32]0); $w.Write([int32]0); $w.Write([uint32]0); $w.Write([uint32]0)
    for ($y = $size - 1; $y -ge 0; $y--) { $w.Write($pixels, $y * $stride, $stride) }
    $w.Write((New-Object byte[] ($maskStride * $size))) # alpha channel does the masking
    $w.Flush()
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$frames = @()
$preview = $null
foreach ($sz in $sizes) {
    $bmp = Get-IconBitmap $sz ($sz -le 24)
    if ($sz -ge 256) {
        $png = ConvertTo-Png $bmp
        $frames += , $png
        $preview = $png
    } else {
        $frames += , (ConvertTo-IconDib $bmp $sz)
    }
}

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter ($out)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$frames[$i].Length); $w.Write([uint32]$offset)
    $offset += $frames[$i].Length
}
foreach ($f in $frames) { $w.Write($f) }
$w.Flush()

[System.IO.File]::WriteAllBytes((Join-Path $assets "Floe.ico"), $out.ToArray())
[System.IO.File]::WriteAllBytes((Join-Path $assets "Floe-256.png"), $preview)
Write-Output "Wrote $(Join-Path $assets 'Floe.ico') ($($sizes.Count) sizes)"
