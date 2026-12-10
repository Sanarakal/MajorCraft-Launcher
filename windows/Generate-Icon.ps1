#Requires -Version 5.1
param(
    [string]$OutputIco = (Join-Path $PSScriptRoot 'Assets\MajorCraft.ico'),
    [string]$MasterPng = (Join-Path $PSScriptRoot 'Assets\icon-master.png')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-HeadIconBitmap([System.Drawing.Image]$SourceImg, [int]$Size) {
    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)

        $pad = if ($Size -le 16) { 0.0 } else { [float]($Size * 0.02) }
        $box = [float]($Size - $pad * 2)
        $g.DrawImage($SourceImg, $pad, $pad, $box, $box)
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
        $bmp = New-HeadIconBitmap -SourceImg $srcImg -Size $s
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
