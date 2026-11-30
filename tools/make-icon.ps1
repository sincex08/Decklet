# Generates src/Decklet.App/Assets/decklet.ico — a multi-resolution application icon.
# Each size is rendered from scratch (vector-style GDI+ drawing) so every entry is crisp.
# ICO entries are written as 32bpp BMP/DIB (maximum compatibility with System.Drawing.Icon
# and the Windows shell); the 256px entry uses PNG because of its size.

Add-Type -AssemblyName System.Drawing

$ErrorActionPreference = 'Stop'

$outDir = Join-Path $PSScriptRoot '..\src\Decklet.App\Assets'
$outDir = [System.IO.Path]::GetFullPath($outDir)
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }
$outFile = Join-Path $outDir 'decklet.ico'

function New-RoundedRectPath([float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc(0, 0, $d, $d, 180, 90)
    $p.AddArc($w - $d, 0, $d, $d, 270, 90)
    $p.AddArc($w - $d, $h - $d, $d, $d, 0, 90)
    $p.AddArc(0, $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-Bitmap([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [float]($s * 0.02)
    $w = [float]($s - 2 * $pad)
    $r = [float]($s * 0.235)

    # Background: rounded square with a blue -> violet diagonal gradient.
    $rect = New-Object System.Drawing.RectangleF($pad, $pad, $w, $w)
    $path = New-RoundedRectPath $w $w $r
    $m = New-Object System.Drawing.Drawing2D.Matrix
    $m.Translate($pad, $pad)
    $path.Transform($m)

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.Color]::FromArgb(255, 84, 141, 240),
        [System.Drawing.Color]::FromArgb(255, 126, 87, 244),
        45.0)
    $g.FillPath($brush, $path)
    $brush.Dispose()

    # Subtle top highlight for depth.
    if ($s -ge 24) {
        $hl = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.RectangleF($pad, $pad, $w, $w * 0.55)),
            [System.Drawing.Color]::FromArgb(46, 255, 255, 255),
            [System.Drawing.Color]::FromArgb(0, 255, 255, 255),
            90.0)
        $g.FillPath($hl, $path)
        $hl.Dispose()
    }

    # Lightning bolt (quick action).
    $pts = @(
        @(0.575, 0.115),
        @(0.275, 0.545),
        @(0.462, 0.545),
        @(0.428, 0.885),
        @(0.742, 0.442),
        @(0.548, 0.442)
    )
    $poly = New-Object System.Drawing.Drawing2D.GraphicsPath
    $poly.AddPolygon([System.Drawing.PointF[]](
        $pts | ForEach-Object { New-Object System.Drawing.PointF([float]($_[0] * $s), [float]($_[1] * $s)) }
    ))
    $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.FillPath($white, $poly)
    $white.Dispose()
    $poly.Dispose()

    $path.Dispose()
    $g.Dispose()
    return $bmp
}

function Get-DibEntry([System.Drawing.Bitmap]$bmp) {
    $w = $bmp.Width
    $h = $bmp.Height

    # BITMAPINFOHEADER — biHeight is doubled for ICO (XOR + AND masks).
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)
    $bw.Write([uint32]40)             # biSize
    $bw.Write([int32]$w)              # biWidth
    $bw.Write([int32]($h * 2))        # biHeight
    $bw.Write([uint16]1)              # biPlanes
    $bw.Write([uint16]32)             # biBitCount
    $bw.Write([uint32]0)              # biCompression = BI_RGB
    $bw.Write([uint32]($w * $h * 4))  # biSizeImage
    $bw.Write([int32]0)               # biXPelsPerMeter
    $bw.Write([int32]0)               # biYPelsPerMeter
    $bw.Write([uint32]0)              # biClrUsed
    $bw.Write([uint32]0)              # biClrImportant

    $rect = New-Object System.Drawing.Rectangle(0, 0, $w, $h)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly,
                          [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $stride = $data.Stride
        $buf = New-Object byte[] ($stride * $h)
        [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $buf, 0, $buf.Length)
        # DIB rows are bottom-up.
        for ($y = $h - 1; $y -ge 0; $y--) {
            $bw.Write($buf, $y * $stride, $w * 4)
        }
    }
    finally {
        $bmp.UnlockBits($data)
    }

    # AND mask: 1bpp, rows padded to 4 bytes, bottom-up. All zeros; alpha does the work.
    $maskRow = [int]([math]::Floor((($w + 31) / 32)) * 4)
    $zeros = New-Object byte[] ($maskRow * $h)
    $bw.Write($zeros, 0, $zeros.Length)

    $bw.Flush()
    $bytes = $ms.ToArray()
    $bw.Dispose()
    $ms.Dispose()
    return ,$bytes
}

function Get-PngEntry([System.Drawing.Bitmap]$bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()
    $ms.Dispose()
    return ,$bytes
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$images = @()

foreach ($s in $sizes) {
    $bmp = New-Bitmap $s
    if ($s -ge 256) {
        $entry = Get-PngEntry $bmp
    }
    else {
        $entry = Get-DibEntry $bmp
    }
    $images += [pscustomobject]@{ Size = $s; Data = $entry }
    $bmp.Dispose()
    Write-Output ("  rendered {0,3}x{0,-3} ({1} bytes)" -f $s, $entry.Length)
}

# ── Assemble the ICO container ────────────────────────────────────────────
$fs = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($fs)

$w.Write([uint16]0)                 # idReserved
$w.Write([uint16]1)                 # idType = 1 (icon)
$w.Write([uint16]$images.Count)     # idCount

$offset = 6 + 16 * $images.Count
foreach ($img in $images) {
    $dim = if ($img.Size -ge 256) { 0 } else { $img.Size }
    $w.Write([byte]$dim)            # bWidth  (0 means 256)
    $w.Write([byte]$dim)            # bHeight
    $w.Write([byte]0)               # bColorCount
    $w.Write([byte]0)               # bReserved
    $w.Write([uint16]1)             # wPlanes
    $w.Write([uint16]32)            # wBitCount
    $w.Write([uint32]$img.Data.Length)  # dwBytesInRes
    $w.Write([uint32]$offset)           # dwImageOffset
    $offset += $img.Data.Length
}

foreach ($img in $images) { $w.Write($img.Data) }
$w.Flush()

[System.IO.File]::WriteAllBytes($outFile, $fs.ToArray())
$w.Dispose()
$fs.Dispose()

$size = (Get-Item $outFile).Length
Write-Output ""
Write-Output ("Wrote {0}  ({1:N0} bytes, {2} sizes)" -f $outFile, $size, $images.Count)
