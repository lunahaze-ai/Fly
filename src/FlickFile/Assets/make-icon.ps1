# Draws FlickFile.ico. Run it again after changing the shape.
Add-Type -AssemblyName System.Drawing
$pngs = foreach ($n in 16,20,24,32,48,64,256) {
  $b = New-Object Drawing.Bitmap $n,$n; $g = [Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
  $s = $n / 256.0; $g.ScaleTransform($s,$s)
  $p = New-Object Drawing.Drawing2D.GraphicsPath; $r = 116
  $p.AddArc(4,4,$r,$r,180,90); $p.AddArc(252-$r,4,$r,$r,270,90); $p.AddArc(252-$r,252-$r,$r,$r,0,90); $p.AddArc(4,252-$r,$r,$r,90,90); $p.CloseFigure()
  $f = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.Point 0,0),(New-Object Drawing.Point 256,256),([Drawing.Color]::FromArgb(92,134,255)),([Drawing.Color]::FromArgb(36,72,205))
  $g.FillPath($f,$p)
  function Poly($c,[single[]]$v) { $pts = for ($i=0;$i -lt $v.Count;$i+=2) { New-Object Drawing.PointF $v[$i],$v[$i+1] }; $g.FillPolygon((New-Object Drawing.SolidBrush $c),[Drawing.PointF[]]$pts) }
  Poly ([Drawing.Color]::White) (44,126,212,52,108,150)
  Poly ([Drawing.Color]::White) (212,52,168,206,122,162)
  Poly ([Drawing.Color]::FromArgb(178,200,255)) (108,150,212,52,122,162,112,204)
  $g.Dispose(); $m = New-Object IO.MemoryStream; $b.Save($m,'Png'); ,@($n,$m.ToArray())
}
$o = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $o
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count); $at = 6 + 16 * $pngs.Count
foreach ($x in $pngs) { $d = [byte]($x[0] % 256); $w.Write($d); $w.Write($d); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$x[1].Length); $w.Write([uint32]$at); $at += $x[1].Length }
foreach ($x in $pngs) { $w.Write([byte[]]$x[1]) }
[IO.File]::WriteAllBytes("$PSScriptRoot\FlickFile.ico", $o.ToArray())
