# Draws Fly.ico and the Linux fly.png: two screens as wings, and the body that they share.
# Run it again after changing the shape. Every size has its own whole-pixel columns, so that the small ones stay sharp.
Add-Type -AssemblyName System.Drawing
function C([string]$hex) { [Drawing.ColorTranslator]::FromHtml($hex) }

# A closed shape with rounded corners. Each corner is x, y, radius.
function Shape($corners) {
  $path = New-Object Drawing.Drawing2D.GraphicsPath; $k = $corners.Count
  for ($i = 0; $i -lt $k; $i++) {
    $p = $corners[$i]; $a = $corners[($i + $k - 1) % $k]; $b = $corners[($i + 1) % $k]
    $ax = $a[0] - $p[0]; $ay = $a[1] - $p[1]; $bx = $b[0] - $p[0]; $by = $b[1] - $p[1]
    $la = [Math]::Sqrt($ax * $ax + $ay * $ay); $lb = [Math]::Sqrt($bx * $bx + $by * $by)
    $ax /= $la; $ay /= $la; $bx /= $lb; $by /= $lb
    $half = [Math]::Acos($ax * $bx + $ay * $by) / 2
    $t = [Math]::Min($p[2] / [Math]::Tan($half), [Math]::Min($la, $lb) * 0.49); $r = $t * [Math]::Tan($half)
    $mx = $ax + $bx; $my = $ay + $by; $lm = [Math]::Sqrt($mx * $mx + $my * $my); $d = $r / [Math]::Sin($half)
    $cx = $p[0] + $mx / $lm * $d; $cy = $p[1] + $my / $lm * $d
    $from = [Math]::Atan2($p[1] + $ay * $t - $cy, $p[0] + $ax * $t - $cx) * 180 / [Math]::PI
    $to = [Math]::Atan2($p[1] + $by * $t - $cy, $p[0] + $bx * $t - $cx) * 180 / [Math]::PI
    $sweep = $to - $from; while ($sweep -gt 180) { $sweep -= 360 }; while ($sweep -lt -180) { $sweep += 360 }
    $path.AddArc([single]($cx - $r), [single]($cy - $r), [single](2 * $r), [single](2 * $r), [single]$from, [single]$sweep)
  }
  $path.CloseFigure(); $path
}

function Fill($g, $path, $x1, $y1, $x2, $y2, $from, $to) {
  $f = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.PointF $x1, $y1), (New-Object Drawing.PointF $x2, $y2), (C $from), (C $to)
  $f.WrapMode = 'TileFlipXY'; $g.FillPath($f, $path); $f.Dispose()
}

# size = margin, wing, gap, body (pixels); twice margin + wing + gap, plus the body, is the size
$columns = [ordered]@{ 16 = 0,5,1,4; 20 = 0,7,1,4; 24 = 0,8,1,6; 32 = 0,10,2,8; 40 = 1,13,2,8; 48 = 1,15,2,12; 64 = 1,20,3,16; 256 = 4,83,13,56 }
$pngs = foreach ($n in $columns.Keys) {
  $m, $wing, $gap, $body = $columns[[object]$n]; $z = if ($n -lt 256) { 8 } else { 1 }; $u = $n / 256.0
  $big = New-Object Drawing.Bitmap ($n * $z), ($n * $z); $g = [Drawing.Graphics]::FromImage($big)
  $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.ScaleTransform($z, $z)
  $in = $m + $wing; $top = -20 * $u; $foot = $n - [Math]::Round(6 * $u)
  $left = (@($m, $top, (32 * $u)), @($in, (78 * $u), (12 * $u)), @($in, (220 * $u), (12 * $u)), @($m, (164 * $u), (64 * $u)))
  $right = foreach ($p in $left) { ,@(($n - $p[0]), $p[1], $p[2]) }
  Fill $g (Shape $left) $m $top $in (200 * $u) '#FFC44D' '#FF8420'
  Fill $g (Shape $right) ($n - $m) $top ($n - $in) (200 * $u) '#FF5F86' '#C4186F'
  $x = $in + $gap; $y = [Math]::Round(42 * $u); $r = $body / 2.0
  Fill $g (Shape (@($x, $y, $r), @(($x + $body), $y, $r), @(($x + $body), $foot, $r), @($x, $foot, $r))) 0 $y 0 $foot '#FF7D45' '#EE3A3C'
  $g.Dispose()
  # Average each block of pixels by its opacity, which keeps the edges clean on any background.
  $b = New-Object Drawing.Bitmap $n, $n; $d = $big.LockBits((New-Object Drawing.Rectangle 0, 0, ($n * $z), ($n * $z)), 'ReadOnly', 'Format32bppPArgb')
  $raw = New-Object byte[] ($d.Stride * $n * $z); [Runtime.InteropServices.Marshal]::Copy($d.Scan0, $raw, 0, $raw.Length); $big.UnlockBits($d)
  for ($py = 0; $py -lt $n; $py++) { for ($px = 0; $px -lt $n; $px++) {
    $s0 = $s1 = $s2 = $s3 = 0
    for ($j = 0; $j -lt $z; $j++) { $o = ($py * $z + $j) * $d.Stride + $px * $z * 4; for ($i = 0; $i -lt $z; $i++) { $s0 += $raw[$o]; $s1 += $raw[$o + 1]; $s2 += $raw[$o + 2]; $s3 += $raw[$o + 3]; $o += 4 } }
    if ($s3 -gt 0) { $b.SetPixel($px, $py, [Drawing.Color]::FromArgb([int]($s3 / $z / $z), [Math]::Min(255, [int](255 * $s2 / $s3)), [Math]::Min(255, [int](255 * $s1 / $s3)), [Math]::Min(255, [int](255 * $s0 / $s3)))) }
  } }
  $s = New-Object IO.MemoryStream; $b.Save($s, 'Png'); ,@($n, $s.ToArray())
}
$o = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $o
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count); $at = 6 + 16 * $pngs.Count
foreach ($x in $pngs) { $d = [byte]($x[0] % 256); $w.Write($d); $w.Write($d); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$x[1].Length); $w.Write([uint32]$at); $at += $x[1].Length }
foreach ($x in $pngs) { $w.Write([byte[]]$x[1]) }
[IO.File]::WriteAllBytes("$PSScriptRoot\Fly.ico", $o.ToArray())
[IO.File]::WriteAllBytes("$PSScriptRoot\..\..\Fly.Linux\Assets\fly.png", $pngs[-1][1])
