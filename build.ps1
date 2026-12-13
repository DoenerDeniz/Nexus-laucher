# Baut NexusLauncher.exe mit dem C#-Compiler, der in Windows schon enthalten ist.
$ErrorActionPreference = 'Stop'
$root  = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw    = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$build = Join-Path $root 'build'
New-Item -ItemType Directory -Force $build | Out-Null

# ---- App-Icon zeichnen (PNG + ICO) -------------------------------------
Add-Type -AssemblyName System.Drawing

function New-IconPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'; $g.InterpolationMode = 'HighQualityBicubic'

    $r = $size * 0.23; $d = $r * 2; $s = $size - 1
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $d, $d, 180, 90); $path.AddArc($s - $d, 0, $d, $d, 270, 90)
    $path.AddArc($s - $d, $s - $d, $d, $d, 0, 90); $path.AddArc(0, $s - $d, $d, $d, 90, 90); $path.CloseFigure()

    $rect = New-Object System.Drawing.Rectangle 0, 0, $size, $size
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 122, 134, 255)), ([System.Drawing.Color]::FromArgb(255, 168, 85, 247)), 45.0
    $g.FillPath($grad, $path)

    # Stilisierter Play-Pfeil mit Kante
    $u = $size / 100.0
    $tri = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF (36 * $u), (27 * $u)),
        (New-Object System.Drawing.PointF (76 * $u), (50 * $u)),
        (New-Object System.Drawing.PointF (36 * $u), (73 * $u)))
    $tp = New-Object System.Drawing.Drawing2D.GraphicsPath
    $tp.AddPolygon($tri)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), (9 * $u)
    $pen.LineJoin = 'Round'
    $g.FillPath([System.Drawing.Brushes]::White, $tp)
    $g.DrawPath($pen, $tp)

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 256, 64, 48, 32, 16
$pngs = @{}
foreach ($sz in $sizes) { $pngs[$sz] = New-IconPng $sz }
[System.IO.File]::WriteAllBytes((Join-Path $build 'app.png'), $pngs[256])

# ICO-Datei mit PNG-Einträgen schreiben
$ico = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $ico
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($sz in $sizes) {
    $dim = if ($sz -ge 256) { 0 } else { $sz }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$pngs[$sz].Length); $bw.Write([UInt32]$offset)
    $offset += $pngs[$sz].Length
}
foreach ($sz in $sizes) { $bw.Write($pngs[$sz]) }
$bw.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $build 'app.ico'), $ico.ToArray())

# ---- Kompilieren --------------------------------------------------------
$refs = @(
    "$fw\WPF\PresentationCore.dll", "$fw\WPF\PresentationFramework.dll", "$fw\WPF\WindowsBase.dll",
    "$fw\System.Xaml.dll", "$fw\System.Management.dll", "$fw\System.Web.Extensions.dll",
    "$fw\System.Drawing.dll", "$fw\System.Core.dll", "$fw\System.dll", "$fw\System.Windows.Forms.dll"
) | ForEach-Object { "/reference:$_" }

$out = Join-Path $root 'NexusLauncher.exe'
& "$fw\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu /out:$out `
    "/win32icon:$build\app.ico" `
    "/resource:$root\src\MainWindow.xaml,Nexus.MainWindow.xaml" `
    "/resource:$build\app.png,Nexus.app.png" `
    $refs "$root\src\*.cs"
if ($LASTEXITCODE -ne 0) { throw "Build fehlgeschlagen" }
Write-Host "OK: $out"
