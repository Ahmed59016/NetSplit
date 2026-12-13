# Generates NetSplit\Assets\app.ico (PNG frames 16-256) with the NetSplit logo.
param([string]$Out = "$PSScriptRoot\..\NetSplit\Assets\app.ico")
Add-Type -AssemblyName System.Drawing
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = foreach ($size in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $r = $size * 0.22; $d = $r * 2; $w = $size - 1
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $d, $d, 180, 90); $path.AddArc($w - $d, 0, $d, $d, 270, 90)
    $path.AddArc($w - $d, $w - $d, $d, $d, 0, 90); $path.AddArc(0, $w - $d, $d, $d, 90, 90); $path.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0x10, 0x16, 0x1D))), $path)
    $glyph = $size * 0.8; $off = ($size - $glyph) / 2
    $g.TranslateTransform($off, $off); $g.ScaleTransform($glyph / 24, $glyph / 24)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(0x4D, 0xB3, 0xFF)), ($(if ($size -le 24) { 3.0 } else { 2.3 }))
    $pen.LineJoin = 'Round'; $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $pts = [System.Drawing.PointF[]]@((New-Object System.Drawing.PointF 4, 6), (New-Object System.Drawing.PointF 10, 6), (New-Object System.Drawing.PointF 14, 12), (New-Object System.Drawing.PointF 10, 18), (New-Object System.Drawing.PointF 4, 18))
    $g.DrawLines($pen, $pts); $g.DrawLine($pen, 20, 6, 14, 6); $g.DrawLine($pen, 20, 18, 14, 18)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    , $ms.ToArray()
}
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$fs = [System.IO.File]::Create($Out); $bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $b = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$b); $bw.Write([byte]$b); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()
"Wrote $Out"
