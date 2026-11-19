# Draws the PC Drop icon: a monitor with a "receive" arrow on a blue gradient.
param(
    [Parameter(Mandatory = $true)][string]$IosIcon,   # 1024px, square, opaque (iOS applies its own mask)
    [Parameter(Mandatory = $true)][string]$PcIcon     # 256px, rounded, transparent corners (toasts)
)
Add-Type -AssemblyName System.Drawing

function New-RoundedPath([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    $p
}

function New-Icon([int]$size, [bool]$rounded, [string]$out) {
    $format = if ($rounded) { [System.Drawing.Imaging.PixelFormat]::Format32bppArgb } else { [System.Drawing.Imaging.PixelFormat]::Format24bppRgb }
    $bmp = New-Object System.Drawing.Bitmap $size, $size, $format
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 1024.0

    $rect = New-Object System.Drawing.RectangleF 0, 0, $size, $size
    $bg = [System.Drawing.Drawing2D.LinearGradientBrush]::new($rect,
        [System.Drawing.Color]::FromArgb(255, 32, 104, 238),
        [System.Drawing.Color]::FromArgb(255, 0, 198, 255), [single]45)
    if ($rounded) { $g.FillPath($bg, (New-RoundedPath 0 0 $size $size (225 * $s))) } else { $g.FillRectangle($bg, $rect) }

    # Soft ripples behind the monitor (the "drop" feel)
    $c = $size / 2
    foreach ($pair in @(@(455, 34), @(375, 46))) {
        $r = $pair[0] * $s
        $ripple = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb($pair[1], 255, 255, 255)), (16 * $s)
        $g.DrawEllipse($ripple, [single]($c - $r), [single]($c - $r), [single](2 * $r), [single](2 * $r))
    }

    $white = [System.Drawing.Color]::White
    $brush = New-Object System.Drawing.SolidBrush $white
    $pen = New-Object System.Drawing.Pen $white, (52 * $s)
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

    # Monitor, neck and base
    $g.DrawPath($pen, (New-RoundedPath (232 * $s) (250 * $s) (560 * $s) (390 * $s) (56 * $s)))
    $g.FillRectangle($brush, [single](476 * $s), [single](660 * $s), [single](72 * $s), [single](70 * $s))
    $g.FillPath($brush, (New-RoundedPath (352 * $s) (722 * $s) (320 * $s) (52 * $s) (26 * $s)))

    # Arrow pointing down into the screen
    $g.DrawLine($pen, [single](512 * $s), [single](332 * $s), [single](512 * $s), [single](548 * $s))
    $head = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new(430 * $s, 470 * $s),
        [System.Drawing.PointF]::new(512 * $s, 552 * $s),
        [System.Drawing.PointF]::new(594 * $s, 470 * $s))
    $g.DrawLines($pen, $head)

    $g.Dispose()
    New-Item -ItemType Directory -Force -Path (Split-Path $out) | Out-Null
    $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

New-Icon 1024 $false $IosIcon
New-Icon 256 $true $PcIcon
"Iconos creados"
