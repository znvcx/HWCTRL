# Dessine l'icône (un rotor) et l'écrit au format .ico, en plusieurs tailles.
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot '..\src\HWCTRL\app.ico'
$images = foreach ($n in 16, 24, 32, 48, 64, 256) {
    $b = New-Object Drawing.Bitmap $n, $n; $g = [Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'
    $k = $n / 64.0; $g.ScaleTransform($k, $k); $g.TranslateTransform(32, 32)
    $colors = '#5B8DEF', '#7F78E8', '#B06BD6', '#E0669F', '#D9793A'
    foreach ($c in $colors) {
        $p = New-Object Drawing.Drawing2D.GraphicsPath
        $p.AddBezier(-4, -7, -14, -16, -12, -28, 1, -31); $p.AddBezier(1, -31, 14, -31, 17, -20, 7, -5); $p.CloseFigure()
        $br = New-Object Drawing.SolidBrush ([Drawing.ColorTranslator]::FromHtml($c)); $g.FillPath($br, $p); $g.RotateTransform(72)
    }
    $g.FillEllipse([Drawing.Brushes]::White, -7, -7, 14, 14)
    $ms = New-Object IO.MemoryStream; $b.Save($ms, [Drawing.Imaging.ImageFormat]::Png); , @($n, $ms.ToArray())
}
$fs = [IO.File]::Create($out); $w = New-Object IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$images.Count); $offset = 6 + 16 * $images.Count
foreach ($i in $images) { $s = [byte]($i[0] % 256); $w.Write($s); $w.Write($s); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$i[1].Length); $w.Write([uint32]$offset); $offset += $i[1].Length }
foreach ($i in $images) { $w.Write([byte[]]$i[1]) }
$w.Close()
