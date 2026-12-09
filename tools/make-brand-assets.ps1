# Builds the app's brand assets from the master logo (docs/assets/obso-logo.png):
#   src/ObsoHwAssistant/Assets/obso-logo.png  - sidebar / About logo (160 px tall)
#   src/ObsoHwAssistant/Assets/app.ico        - exe and window icon (16-256 px, PNG-compressed entries)
# Pass -Source to rebuild the master from a larger original first.
param([string]$Source)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$master = Join-Path $root 'docs\assets\obso-logo.png'
$assets = Join-Path $root 'src\ObsoHwAssistant\Assets'

function Resize([System.Drawing.Image]$img, [int]$w, [int]$h, [int]$canvasW = $w, [int]$canvasH = $h) {
    $bmp = New-Object System.Drawing.Bitmap $canvasW, $canvasH, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = 'HighQualityBicubic'; $g.SmoothingMode = 'HighQuality'; $g.PixelOffsetMode = 'HighQuality'; $g.CompositingQuality = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.DrawImage($img, [int](($canvasW - $w) / 2), [int](($canvasH - $h) / 2), $w, $h)
    $g.Dispose()
    return $bmp
}

function Save-Png([System.Drawing.Bitmap]$bmp, [string]$path) { $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png) }

if ($Source) {
    $src = [System.Drawing.Image]::FromFile((Resolve-Path $Source))
    $h = 512; $w = [int]($src.Width * $h / $src.Height)
    $m = Resize $src $w $h; Save-Png $m $master; $m.Dispose(); $src.Dispose()
}

$logo = [System.Drawing.Image]::FromFile($master)
try {
    # Sidebar / About logo
    $h = 160; $w = [int]($logo.Width * $h / $logo.Height)
    $b = Resize $logo $w $h; Save-Png $b (Join-Path $assets 'obso-logo.png'); $b.Dispose()

    # Icon: logo centred on a square transparent canvas
    $sizes = 16, 24, 32, 48, 64, 128, 256
    $pngs = foreach ($s in $sizes) {
        $ih = $s; $iw = [int]($logo.Width * $ih / $logo.Height)
        $bmp = Resize $logo $iw $ih $s $s
        $ms = New-Object System.IO.MemoryStream; $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
        , $ms.ToArray()
    }
    $out = New-Object System.IO.MemoryStream; $bw = New-Object System.IO.BinaryWriter $out
    $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]; $dim = if ($s -ge 256) { 0 } else { $s }
        $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
        $offset += $pngs[$i].Length
    }
    foreach ($p in $pngs) { $bw.Write($p) }
    [System.IO.File]::WriteAllBytes((Join-Path $assets 'app.ico'), $out.ToArray())
}
finally { $logo.Dispose() }
Write-Host "Brand assets written to $assets"
