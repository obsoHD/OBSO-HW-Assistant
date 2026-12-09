# Builds the app's brand assets from the master logo (docs/assets/obso-logo.png):
#   src/ObsoHwAssistant/Assets/obso-logo.png  - sidebar / About logo (160 px tall)
#   (app.ico is built by tools/make-app-icon.py)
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
}
finally { $logo.Dispose() }
Write-Host "Brand assets written to $assets"
