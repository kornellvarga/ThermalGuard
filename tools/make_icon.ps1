# Draws the app icon (a dark disc with the two gauge rings) into icon.ico with PNG entries 16-256 px.
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot -Parent
$sizes = 256, 64, 48, 32, 24, 16
$pngs = foreach ($n in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $n, $n, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $k = $n / 64.0
    $bg = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 26, 28, 34))
    $g.FillEllipse($bg, 1 * $k, 1 * $k, 62 * $k, 62 * $k)
    $ring = {
        param($r, $w, $color, $sweep)
        $rect = New-Object System.Drawing.RectangleF ((32 - $r) * $k), ((33 - $r) * $k), (2 * $r * $k), (2 * $r * $k)
        $track = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(60, 255, 255, 255)), ($w * $k)
        $track.StartCap = 'Round'; $track.EndCap = 'Round'
        $g.DrawArc($track, $rect, 135, 270)
        $p = New-Object System.Drawing.Pen $color, ($w * $k)
        $p.StartCap = 'Round'; $p.EndCap = 'Round'
        $g.DrawArc($p, $rect, 135, $sweep)
    }
    & $ring 23 7 ([System.Drawing.Color]::FromArgb(255, 255, 150, 74)) 205
    & $ring 13 6 ([System.Drawing.Color]::FromArgb(255, 72, 214, 160)) 140
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $n = $sizes[$i]; $len = $pngs[$i].Length
    $w.Write([byte]($n % 256)); $w.Write([byte]($n % 256)); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$len); $w.Write([uint32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $w.Write($p) }
[System.IO.File]::WriteAllBytes("$root\icon.ico", $out.ToArray())
"icon.ico written"
