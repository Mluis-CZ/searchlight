<#
.SYNOPSIS
    Builds Assets\Searchlight-update.ico: the shipped Searchlight.ico with an orange notification
    dot, used as the tray icon while an update is waiting. Re-run after changing Searchlight.ico.
#>
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class IconNative {
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr LoadImageW(IntPtr h, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
}
"@

$assets = Join-Path (Split-Path -Parent $PSScriptRoot) "src\Searchlight.App\Assets"
$source = Join-Path $assets "Searchlight.ico"
$out = Join-Path $assets "Searchlight-update.ico"
$sizes = 16, 20, 24, 32, 48, 64, 256
$frames = @()

foreach ($s in $sizes) {
    # Win32 decoder (what the tray uses) — handles PNG and BMP frames alike
    $h = [IconNative]::LoadImageW([IntPtr]::Zero, $source, 1, $s, $s, 0x10)
    if ($h -eq [IntPtr]::Zero) { throw "Could not load $s px frame from $source" }
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.DrawIcon([System.Drawing.Icon]::FromHandle($h), (New-Object System.Drawing.Rectangle 0, 0, $s, $s))
    [void][IconNative]::DestroyIcon($h)

    # Dot in the top-right: ~40% of the icon so it reads at 16 px; dark ring keeps it separate from the glyph
    $g.SmoothingMode = 'AntiAlias'
    $d = [Math]::Max(6, [Math]::Round($s * 0.42))
    $ring = [Math]::Max(1, [Math]::Round($s * 0.06))
    $x = $s - $d
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 32, 32, 32))), $x - $ring, -$ring + 0, $d + $ring, $d + $ring)
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 255, 140, 0))), $x, 0, $d - 1, $d - 1)
    $g.Dispose()

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $frames += , @{ Size = $s; Data = $ms.ToArray() }
    $ms.Dispose(); $bmp.Dispose()
}

# ICO container with PNG frames (supported since Vista)
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $bw.Write([byte]($f.Size -band 0xFF)); $bw.Write([byte]($f.Size -band 0xFF))
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$f.Data.Length); $bw.Write([uint32]$offset)
    $offset += $f.Data.Length
}
foreach ($f in $frames) { $bw.Write($f.Data) }
$bw.Flush(); $fs.Close()
Write-Host "Badge icon written: $out"
