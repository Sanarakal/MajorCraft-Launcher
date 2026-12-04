#Requires -Version 5.1
param(
    [string]$OutputIco = (Join-Path $PSScriptRoot 'Assets\MajorCraft.ico'),
    [string]$MasterPng = (Join-Path $PSScriptRoot 'Assets\icon-master.png')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-BadgeBitmap([System.Drawing.Image]$SourceImg, [int]$Size) {
    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)

        $pad = if ($Size -le 16) { 0.0 } else { [float]($Size * 0.03) }
        $box = [float]($Size - $pad * 2)
        $rad = [float]($box * 0.22)
        $d = $rad * 2

        $bgPath = New-Object System.Drawing.Drawing2D.GraphicsPath
        $bgPath.AddArc($pad, $pad, $d, $d, 180, 90)
        $bgPath.AddArc($pad + $box - $d, $pad, $d, $d, 270, 90)
        $bgPath.AddArc($pad + $box - $d, $pad + $box - $d, $d, $d, 0, 90)
        $bgPath.AddArc($pad, $pad + $box - $d, $d, $d, 90, 90)
        $bgPath.CloseFigure()

        $state = $g.Save()
        $g.SetClip($bgPath)
        $zoom = $box * 0.04
        $g.DrawImage($SourceImg, ($pad - $zoom), ($pad - $zoom * 0.5), ($box + $zoom * 2), ($box + $zoom * 2))
        $g.Restore($state)

        if ($Size -ge 24) {
            $pt1 = New-Object System.Drawing.PointF($pad, $pad)
            $pt2 = New-Object System.Drawing.PointF(($pad + $box), ($pad + $box))
            $borderBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                $pt1, $pt2,
                [System.Drawing.Color]::FromArgb(235, 255, 107, 43),
                [System.Drawing.Color]::FromArgb(235, 139, 92, 246)
            )
            $penWidth = [Math]::Max(1.2, [float]($Size * 0.036))
            $borderPen = New-Object System.Drawing.Pen($borderBrush, $penWidth)
            $g.DrawPath($borderPen, $bgPath)
            $borderPen.Dispose()
            $borderBrush.Dispose()
        }
        $bgPath.Dispose()
    } finally {
        $g.Dispose()
    }
    return $bmp
}

if (-not (Test-Path -LiteralPath $MasterPng -PathType Leaf)) {
    throw "Master icon PNG not found: $MasterPng"
}

$sizes = @(16, 32, 48, 64, 256)
$pngBlobs = New-Object 'System.Collections.Generic.List[byte[]]'
$srcImg = [System.Drawing.Image]::FromFile($MasterPng)
try {
    foreach ($s in $sizes) {
        $bmp = New-BadgeBitmap -SourceImg $srcImg -Size $s
        $ms = New-Object System.IO.MemoryStream
        try {
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            $pngBlobs.Add($ms.ToArray())
        } finally {
            $ms.Dispose()
            $bmp.Dispose()
        }
    }
} finally {
    $srcImg.Dispose()
}

$dir = Split-Path -Parent $OutputIco
if ($dir) { New-Item -ItemType Directory -Force $dir | Out-Null }

$fs = [System.IO.File]::Create($OutputIco)
$bw = New-Object System.IO.BinaryWriter($fs)
try {
    # ICONDIR header
    $bw.Write([UInt16]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]$sizes.Count)

    $offset = 6 + (16 * $sizes.Count)
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dim = if ($sizes[$i] -ge 256) { [byte]0 } else { [byte]$sizes[$i] }
        $blob = $pngBlobs[$i]
        $bw.Write($dim)
        $bw.Write($dim)
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([UInt16]1)
        $bw.Write([UInt16]32)
        $bw.Write([UInt32]$blob.Length)
        $bw.Write([UInt32]$offset)
        $offset += $blob.Length
    }
    foreach ($blob in $pngBlobs) {
        $bw.Write($blob)
    }
} finally {
    $bw.Dispose()
    $fs.Dispose()
}

Write-Host "Generated $OutputIco ($((Get-Item $OutputIco).Length) bytes)"
