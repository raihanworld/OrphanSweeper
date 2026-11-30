# Builds OrphanSweeper.exe with the C# compiler that ships with Windows.
# Usage:  powershell -ExecutionPolicy Bypass -File build.ps1

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$ico  = Join-Path $root 'app.ico'
$exe  = Join-Path $root 'OrphanSweeper.exe'

function New-AppIcon([string]$path) {
    Add-Type -AssemblyName System.Drawing
    $sizes = 16, 20, 24, 32, 40, 48, 64, 256
    $pngs = foreach ($s in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap $s, $s
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = 'AntiAlias'
        $g.PixelOffsetMode = 'HighQuality'
        $g.TextRenderingHint = 'AntiAlias'

        $e = [single]$s
        $d = [single]($s * 0.44)
        $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
        $tile.AddArc(0, 0, $d, $d, 180, 90)
        $tile.AddArc($e - $d, 0, $d, $d, 270, 90)
        $tile.AddArc($e - $d, $e - $d, $d, $d, 0, 90)
        $tile.AddArc(0, $e - $d, $d, $d, 90, 90)
        $tile.CloseFigure()

        $rect = New-Object System.Drawing.RectangleF 0, 0, $e, $e
        $top = [System.Drawing.Color]::FromArgb(59, 130, 246)
        $bottom = [System.Drawing.Color]::FromArgb(29, 78, 216)
        $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $top, $bottom, ([single]90)
        $g.FillPath($brush, $tile)

        # Broom glyph from the icon font that ships with Windows.
        $font = New-Object System.Drawing.Font 'Segoe MDL2 Assets', ([single]($s * 0.58)), ([System.Drawing.FontStyle]::Regular), ([System.Drawing.GraphicsUnit]::Pixel)
        $format = New-Object System.Drawing.StringFormat
        $format.Alignment = 'Center'
        $format.LineAlignment = 'Center'
        $g.DrawString([string][char]0xEA99, $font, [System.Drawing.Brushes]::White, $rect, $format)
        $g.Dispose()

        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        , $ms.ToArray()
    }

    $writer = New-Object System.IO.BinaryWriter ([System.IO.File]::Create($path))
    try {
        $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
            $writer.Write([byte]$dim); $writer.Write([byte]$dim)
            $writer.Write([byte]0); $writer.Write([byte]0)
            $writer.Write([uint16]1); $writer.Write([uint16]32)
            $writer.Write([uint32]$pngs[$i].Length); $writer.Write([uint32]$offset)
            $offset += $pngs[$i].Length
        }
        foreach ($png in $pngs) { $writer.Write([byte[]]$png) }
    }
    finally { $writer.Close() }
}

if (-not (Test-Path $ico)) { New-AppIcon $ico }

# A running copy locks the exe, so close it before overwriting: ask nicely
# first (removes the tray icon cleanly), then force it if it is still there.
if ((Get-Process OrphanSweeper -ErrorAction SilentlyContinue) -and (Test-Path $exe)) {
    Start-Process $exe -ArgumentList '--quit' -Wait
    for ($i = 0; $i -lt 20 -and (Get-Process OrphanSweeper -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 150 }
}
$running = Get-Process OrphanSweeper -ErrorAction SilentlyContinue
if ($running) { $running | Stop-Process -Force; Start-Sleep -Milliseconds 500 }

& $csc /nologo /codepage:65001 /target:winexe /optimize+ /platform:anycpu "/win32icon:$ico" "/out:$exe" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    (Join-Path $root 'OrphanSweeper.cs')
if ($LASTEXITCODE -ne 0) { throw "Build failed (csc exit code $LASTEXITCODE)" }
"Built $exe"
