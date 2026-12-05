# Draws ClipVault's icon, a clipboard with a keyhole, and writes src\ClipVault.App\Assets\AppIcon.ico.
# Each size is drawn on its own, with its edges on whole pixels, so the small ones stay sharp.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$target = Join-Path $PSScriptRoot '..\src\ClipVault.App\Assets\AppIcon.ico'

$slate = [System.Drawing.Color]::FromArgb(0x4E, 0x6E, 0x8E)
$paper = [System.Drawing.Color]::FromArgb(0xF6, 0xF2, 0xE9)
$brass = [System.Drawing.Color]::FromArgb(0xE0, 0xAD, 0x4B)
$ink = [System.Drawing.Color]::FromArgb(0x2F, 0x45, 0x58)

# Coordinates are on a 64 unit square.
function Add-Rounded($g, $color, $scale, $left, $top, $right, $bottom, $radius) {
    $x = [Math]::Round($left * $scale); $y = [Math]::Round($top * $scale)
    $w = [Math]::Round($right * $scale) - $x; $h = [Math]::Round($bottom * $scale) - $y
    $d = [Math]::Max(1.0, 2 * $radius * $scale)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    $brush = New-Object System.Drawing.SolidBrush $color
    $g.FillPath($brush, $path)
    $brush.Dispose(); $path.Dispose()
}

function New-Frame([int]$size) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $s = $size / 64.0
    Add-Rounded $g $slate $s 7 8 57 63 8      # board
    Add-Rounded $g $paper $s 13 16 51 57 3    # sheet
    Add-Rounded $g $brass $s 20 1 44 17 4     # clip
    $brush = New-Object System.Drawing.SolidBrush $ink
    $round = [single](2 * [Math]::Round(7 * $s)) # an even width sits on the pixels around the middle
    $g.FillEllipse($brush, [single](32 * $s - $round / 2), [single][Math]::Round(25 * $s), $round, $round)
    $stem = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ([single](29 * $s)), ([single](35 * $s))),
        (New-Object System.Drawing.PointF ([single](35 * $s)), ([single](35 * $s))),
        (New-Object System.Drawing.PointF ([single](37 * $s)), ([single](49 * $s))),
        (New-Object System.Drawing.PointF ([single](27 * $s)), ([single](49 * $s))))
    $g.FillPolygon($brush, $stem)
    $brush.Dispose(); $g.Dispose()
    $bitmap
}

# An icon image: a PNG for the largest size, a bottom-up 32 bit bitmap with an empty mask for the others.
function ConvertTo-IconImage($bitmap) {
    $out = New-Object System.IO.MemoryStream
    $size = $bitmap.Width
    if ($size -ge 256) {
        $bitmap.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
        return , $out.ToArray()
    }
    $maskRow = [Math]::Floor(($size + 31) / 32) * 4
    $writer = New-Object System.IO.BinaryWriter $out
    foreach ($value in 40, $size, (2 * $size)) { $writer.Write([int]$value) }
    $writer.Write([int16]1); $writer.Write([int16]32)
    foreach ($value in 0, ($size * $size * 4 + $maskRow * $size), 0, 0, 0, 0) { $writer.Write([int]$value) }
    $area = New-Object System.Drawing.Rectangle 0, 0, $size, $size
    $data = $bitmap.LockBits($area, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, $bitmap.PixelFormat)
    $row = New-Object byte[] ($size * 4)
    for ($y = $size - 1; $y -ge 0; $y--) {
        [System.Runtime.InteropServices.Marshal]::Copy([IntPtr]($data.Scan0.ToInt64() + $y * $data.Stride), $row, 0, $row.Length)
        $writer.Write($row)
    }
    $bitmap.UnlockBits($data)
    $writer.Write((New-Object byte[] ($maskRow * $size)))
    $writer.Flush()
    , $out.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = foreach ($size in $sizes) {
    $bitmap = New-Frame $size
    , (ConvertTo-IconImage $bitmap)
    $bitmap.Dispose()
}

$file = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $file
$writer.Write([int16]0); $writer.Write([int16]1); $writer.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $side = [byte]($sizes[$i] % 256) # 256 is written as 0
    $writer.Write($side); $writer.Write($side); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([int16]1); $writer.Write([int16]32)
    $writer.Write([int]$images[$i].Length); $writer.Write([int]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $writer.Write([byte[]]$image) }
$writer.Flush()
[System.IO.File]::WriteAllBytes([System.IO.Path]::GetFullPath($target), $file.ToArray())
"$($sizes.Count) sizes, $($file.Length) bytes"
