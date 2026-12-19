# Generates the AiProvider Router application icons (PNG + multi-size ICO).
# Usage: pwsh -File tools/generate-icons.ps1
Add-Type -AssemblyName System.Drawing

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root 'src\AiProviderRouter.App\Assets'
New-Item -ItemType Directory -Force -Path $assets | Out-Null

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconBitmap([int]$size, [string]$topColor, [string]$bottomColor) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = $size * 0.045
    $rect = New-RoundedRectPath $pad $pad ($size - 2 * $pad) ($size - 2 * $pad) ($size * 0.22)
    $gradient = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, 0)),
        (New-Object System.Drawing.PointF($size, $size)),
        [System.Drawing.ColorTranslator]::FromHtml($topColor),
        [System.Drawing.ColorTranslator]::FromHtml($bottomColor))
    $g.FillPath($gradient, $rect)

    # Soft top highlight for depth.
    $highlightRect = New-RoundedRectPath ($pad * 1.5) ($pad * 1.5) ($size - 3 * $pad) (($size - 3 * $pad) * 0.48) ($size * 0.18)
    $highlight = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(26, 255, 255, 255))
    $g.FillPath($highlight, $highlightRect)

    # Route glyph: two inputs merge into one output.
    $penWidth = [Math]::Max(1.15, $size * 0.068)
    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, $penWidth)
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    $ax = $size * 0.265; $ay = $size * 0.335
    $bx = $size * 0.265; $by = $size * 0.665
    $mx = $size * 0.435
    $jx = $size * 0.585; $jy = $size * 0.5
    $ox = $size * 0.715; $oy = $size * 0.5

    $g.DrawLine($pen, $ax, $ay, $mx, $ay)
    $g.DrawLine($pen, $mx, $ay, $jx, $jy)
    $g.DrawLine($pen, $bx, $by, $mx, $by)
    $g.DrawLine($pen, $mx, $by, $jx, $jy)
    $g.DrawLine($pen, $jx, $jy, $ox, $oy)

    $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $inputR = $size * 0.068
    $g.FillEllipse($white, $ax - $inputR, $ay - $inputR, 2 * $inputR, 2 * $inputR)
    $g.FillEllipse($white, $bx - $inputR, $by - $inputR, 2 * $inputR, 2 * $inputR)

    $outputR = $size * 0.105
    $g.FillEllipse($white, $ox - $outputR, $oy - $outputR, 2 * $outputR, 2 * $outputR)
    $innerBrush = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml($topColor))
    $innerR = $size * 0.045
    $g.FillEllipse($innerBrush, $ox - $innerR, $oy - $innerR, 2 * $innerR, 2 * $innerR)

    $pen.Dispose(); $gradient.Dispose(); $rect.Dispose(); $highlightRect.Dispose(); $highlight.Dispose(); $white.Dispose(); $innerBrush.Dispose()
    $g.Dispose()
    return $bmp
}

function Write-Ico([string]$path, [int[]]$sizes, [string]$topColor, [string]$bottomColor) {
    $frames = @()
    foreach ($s in $sizes) {
        $bmp = New-IconBitmap $s $topColor $bottomColor
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $frames += ,@($s, $ms.ToArray())
        $bmp.Dispose(); $ms.Dispose()
    }

    $fs = [System.IO.File]::Create($path)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $s = [int]$frame[0]; $bytes = [byte[]]$frame[1]
        $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
        $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
        $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([uint16]1); $bw.Write([uint16]32)
        $bw.Write([uint32]$bytes.Length); $bw.Write([uint32]$offset)
        $offset += $bytes.Length
    }
    foreach ($frame in $frames) { $bw.Write([byte[]]$frame[1]) }
    $bw.Flush(); $bw.Dispose(); $fs.Dispose()
}

$icoSizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
Write-Ico (Join-Path $assets 'AppIcon.ico') $icoSizes '#3B82F6' '#0D9488'
Write-Ico (Join-Path $assets 'AppIconStopped.ico') $icoSizes '#64748B' '#334155'

$big = New-IconBitmap 256 '#3B82F6' '#0D9488'
$big.Save((Join-Path $assets 'AppIcon.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$big.Dispose()

Get-ChildItem $assets | Select-Object Name, Length
