# Generates src/ObsoHwAssistant/Assets/app.ico: dark rounded tile with three rising bars in the mode colours.
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot '..\src\ObsoHwAssistant\Assets\app.ico'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

function Rounded([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); $p
}

function Render([int]$size) {
    $s = [float]$size
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $tile = Rounded 0 0 $s $s ($s * 0.22)
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.PointF(0, 0)), (New-Object System.Drawing.PointF(0, $s)),
        [System.Drawing.Color]::FromArgb(48, 52, 60), [System.Drawing.Color]::FromArgb(24, 26, 31))
    $g.FillPath($bg, $tile)
    $colors = @([System.Drawing.Color]::FromArgb(92, 168, 255), [System.Drawing.Color]::FromArgb(64, 214, 140), [System.Drawing.Color]::FromArgb(255, 150, 64))
    $pad = $s * 0.2; $gap = $s * 0.08
    $w = ($s - 2 * $pad - 2 * $gap) / 3
    $base = $s - $pad
    $heights = @(0.30, 0.45, 0.60)
    for ($i = 0; $i -lt 3; $i++) {
        $h = $s * $heights[$i]
        $bar = Rounded ($pad + $i * ($w + $gap)) ($base - $h) $w $h ([math]::Max(1, $w * 0.3))
        $b = New-Object System.Drawing.SolidBrush $colors[$i]
        $g.FillPath($b, $bar); $b.Dispose(); $bar.Dispose()
    }
    $g.Dispose()
    $bmp
}

# ICO with PNG-compressed entries
$sizes = 16, 20, 24, 32, 48, 64, 128, 256
$pngs = foreach ($sz in $sizes) { $ms = New-Object IO.MemoryStream; (Render $sz).Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); , $ms.ToArray() }
$fs = [IO.File]::Create($out)
$bw = New-Object IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]
    $bw.Write([byte]($sz % 256)); $bw.Write([byte]($sz % 256)); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()
(Render 256).Save((Join-Path $PSScriptRoot 'icon-preview.png'))
"wrote $out"
