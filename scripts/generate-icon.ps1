Add-Type -AssemblyName System.Drawing

$out = Join-Path (Split-Path -Parent $PSScriptRoot) "src\Searchlight.App\Assets\Searchlight.ico"
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = @()

foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $u = $s / 256.0

    # nearly-invisible dark rounded-square backdrop (faint navy tint only)
    $rect = New-Object System.Drawing.RectangleF (2 * $u), (2 * $u), (252 * $u), (252 * $u)
    $d = 64 * $u
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
    $path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
    $path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(28, 27, 59, 102))), $path)

    # enlarged magnifier: thick white ring + light-blue rounded handle
    $cx = 104 * $u; $cy = 100 * $u; $r = 70 * $u; $stroke = 38 * $u
    $penW = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), $stroke
    $g.DrawEllipse($penW, ($cx - $r), ($cy - $r), $r * 2, $r * 2)

    $ang = [Math]::PI / 4
    $inner = $r + $stroke / 2 - 2 * $u
    $len = 66 * $u
    $x1 = $cx + [Math]::Cos($ang) * $inner; $y1 = $cy + [Math]::Sin($ang) * $inner
    $x2 = $cx + [Math]::Cos($ang) * ($inner + $len); $y2 = $cy + [Math]::Sin($ang) * ($inner + $len)
    $penB = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 96, 205, 255)), $stroke
    $penB.StartCap = 'Round'; $penB.EndCap = 'Round'
    $g.DrawLine($penB, [single]$x1, [single]$y1, [single]$x2, [single]$y2)

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , @{ Size = $s; Data = $ms.ToArray() }
    $ms.Dispose(); $g.Dispose(); $bmp.Dispose()
}

$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($p in $pngs) {
    $bw.Write([byte]($p.Size -band 0xFF)); $bw.Write([byte]($p.Size -band 0xFF))
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$p.Data.Length); $bw.Write([uint32]$offset)
    $offset += $p.Data.Length
}
foreach ($p in $pngs) { $bw.Write($p.Data) }
$bw.Flush(); $fs.Close()
Write-Host "Icon written: $out ($sizes sizes)"
