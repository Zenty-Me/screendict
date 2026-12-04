<#
    ScreenDict 图标生成器（方案 A）：#4F46E5 圆角底 + 白色放大镜 + 镜头内“文”。
    16/24 px 去掉字形并放大镜身与线宽，保证托盘与任务栏处干净可辨；
    32 px 起在镜头内绘制“文”。
    用 GDI+ 渲染 16/24/32/48/64/256 px PNG 帧，再打包成多尺寸 ICO。
    用法：powershell -NoProfile -ExecutionPolicy Bypass -File tools/gen-icon.ps1
#>
[CmdletBinding()]
param(
    [string]$OutFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $OutFile -or $OutFile.Trim().Length -eq 0) {
    $OutFile = Join-Path $repoRoot 'assets\screendict.ico'
}
$outFull = [System.IO.Path]::GetFullPath($OutFile)
$outDir = Split-Path -Parent $outFull
if (-not (Test-Path -LiteralPath $outDir)) {
    [void](New-Item -ItemType Directory -Path $outDir -Force)
}

# --- 字体：优先中文字体，保证“文”有字形 ---------------------------------
$glyphFamily = $null
foreach ($name in @('Microsoft YaHei UI', 'Microsoft YaHei', 'SimHei', 'Segoe UI')) {
    try {
        $family = [System.Drawing.FontFamily]::new($name)
        if ($family.Name) { $glyphFamily = $family; break }
    }
    catch { }
}
if (-not $glyphFamily) { $glyphFamily = [System.Drawing.FontFamily]::GenericSansSerif }

$white = [System.Drawing.Color]::White
$bgTop = [System.Drawing.Color]::FromArgb(255, 0x5A, 0x55, 0xED)    # 以 #4F46E5 为中间色，自上而下轻微加深
$bgBottom = [System.Drawing.Color]::FromArgb(255, 0x44, 0x3A, 0xD5)

# 放大镜比例：小尺寸放大镜头与线宽，“文”只在 32 px 起绘制（16/24 无可读空间）
$profiles = @{
    16  = @{ LensX = 0.445; LensY = 0.430; LensR = 0.272; Ring = 0.095; Handle = 0.145 }
    24  = @{ LensX = 0.445; LensY = 0.430; LensR = 0.258; Ring = 0.094; Handle = 0.128 }
    32  = @{ LensX = 0.445; LensY = 0.430; LensR = 0.252; Ring = 0.082; Handle = 0.110 }
    48  = @{ LensX = 0.445; LensY = 0.430; LensR = 0.245; Ring = 0.074; Handle = 0.100 }
    64  = @{ LensX = 0.445; LensY = 0.430; LensR = 0.245; Ring = 0.072; Handle = 0.098 }
    256 = @{ LensX = 0.445; LensY = 0.430; LensR = 0.245; Ring = 0.072; Handle = 0.098 }
}
# 手柄尖端固定在右下 45°，各尺寸共用同一视觉重心
$tipX = 0.795
$tipY = 0.790

function New-RoundedRectPath([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Add-GlyphPath([System.Drawing.Drawing2D.GraphicsPath]$path, [string]$text, [single]$em) {
    $fmt = [System.Drawing.StringFormat]::GenericTypographic
    $path.AddString($text, $glyphFamily, [int][System.Drawing.FontStyle]::Bold, $em,
        [System.Drawing.PointF]::new(0, 0), $fmt)
}

function Resample-Image([System.Drawing.Bitmap]$src, [int]$w, [int]$h) {
    $dst = [System.Drawing.Bitmap]::new($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($dst)
    try {
        $g.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
        $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.DrawImage($src, [System.Drawing.Rectangle]::new(0, 0, $w, $h))
    }
    finally { $g.Dispose() }
    return $dst
}

function New-IconFrame([int]$size) {
    $ss = 4
    if ($size -le 32) { $ss = 8 }
    if ($size -ge 256) { $ss = 2 }

    $p = $profiles[$size]
    $u = [single]($size * $ss)
    $bmp = [System.Drawing.Bitmap]::new([int]$u, [int]$u, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)

        # 圆角底：满幅 + 22.5% 圆角
        $tile = New-RoundedRectPath 0 0 $u $u ([single]($u * 0.225))
        $rect = [System.Drawing.RectangleF]::new(0, 0, $u, $u)
        $bgBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new($rect, $bgTop, $bgBottom,
            [System.Drawing.Drawing2D.LinearGradientMode]::Vertical)
        try { $g.FillPath($bgBrush, $tile) } finally { $bgBrush.Dispose(); $tile.Dispose() }

        $cx = [single]($u * $p.LensX)
        $cy = [single]($u * $p.LensY)
        $r = [single]($u * $p.LensR)
        $ringW = [single]($u * $p.Ring)

        $ringPen = [System.Drawing.Pen]::new($white, $ringW)
        try { $g.DrawEllipse($ringPen, $cx - $r, $cy - $r, $r * 2, $r * 2) } finally { $ringPen.Dispose() }

        # 手柄沿 45° 伸出，起点略压在圆环上，避免接缝
        $diag = [single][Math]::Sqrt(0.5)
        $startR = [single]($r * 0.92)
        $handlePen = [System.Drawing.Pen]::new($white, [single]($u * $p.Handle))
        $handlePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $handlePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        try {
            $g.DrawLine($handlePen,
                $cx + $diag * $startR, $cy + $diag * $startR,
                [single]($u * $tipX), [single]($u * $tipY))
        }
        finally { $handlePen.Dispose() }

        # 镜头内“文”：32 px 起才放字，16/24 只保留干净的放大镜
        if ($size -ge 32) {
            $innerR = [single]($r - $ringW / 2)
            $glyph = [System.Drawing.Drawing2D.GraphicsPath]::new()
            try {
                Add-GlyphPath $glyph '文' 100
                $b = $glyph.GetBounds()
                $scale = [single]([Math]::Min(($innerR * 1.32) / $b.Width, ($innerR * 1.34) / $b.Height))
                $m = [System.Drawing.Drawing2D.Matrix]::new()
                try {
                    $m.Translate(-($b.X + $b.Width / 2), -($b.Y + $b.Height / 2))
                    $m.Scale($scale, $scale, [System.Drawing.Drawing2D.MatrixOrder]::Append)
                    $m.Translate($cx, $cy, [System.Drawing.Drawing2D.MatrixOrder]::Append)
                    $glyph.Transform($m)
                }
                finally { $m.Dispose() }
                $glyphBrush = [System.Drawing.SolidBrush]::new($white)
                try { $g.FillPath($glyphBrush, $glyph) } finally { $glyphBrush.Dispose() }
            }
            finally { $glyph.Dispose() }
        }
    }
    finally {
        $g.Dispose()
    }

    # 先逐级减半再落到目标尺寸：一次性双三次缩小会把小尺寸边缘糊成灰边
    $cur = $bmp
    while ($cur.Width -gt $size * 2) {
        $next = Resample-Image $cur ([int]($cur.Width / 2)) ([int]($cur.Width / 2))
        if (-not [object]::ReferenceEquals($cur, $bmp)) { $cur.Dispose() }
        $cur = $next
    }
    $small = Resample-Image $cur $size $size
    if (-not [object]::ReferenceEquals($cur, $bmp)) { $cur.Dispose() }
    $bmp.Dispose()
    return $small
}

$sizes = @(16, 24, 32, 48, 64, 256)
$frames = @()
foreach ($sz in $sizes) {
    $frame = New-IconFrame $sz
    try {
        $ms = [System.IO.MemoryStream]::new()
        $frame.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $frames += [pscustomobject]@{ Size = $sz; Bytes = $ms.ToArray() }
        $ms.Dispose()
    }
    finally { $frame.Dispose() }
}

# ICO：6 字节头 + 每帧 16 字节目录项 + PNG 负载（256 px 的宽高写 0）
$fs = [System.IO.File]::Create($outFull)
$bw = [System.IO.BinaryWriter]::new($fs)
try {
    $bw.Write([uint16]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]$frames.Count)

    $offset = 6 + 16 * $frames.Count
    foreach ($f in $frames) {
        $dim = [byte]0
        if ($f.Size -lt 256) { $dim = [byte]$f.Size }
        $bw.Write($dim)
        $bw.Write($dim)
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([uint16]1)
        $bw.Write([uint16]32)
        $bw.Write([uint32]$f.Bytes.Length)
        $bw.Write([uint32]$offset)
        $offset += $f.Bytes.Length
    }
    foreach ($f in $frames) { $bw.Write([byte[]]$f.Bytes) }
}
finally {
    $bw.Dispose()
    $fs.Dispose()
}

$info = Get-Item -LiteralPath $outFull
Write-Host ("OK {0} ({1:N0} bytes, {2} frames: {3})" -f $info.FullName, $info.Length, $frames.Count, ($sizes -join '/')) -ForegroundColor Green