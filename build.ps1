$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

Add-Type -AssemblyName System.Drawing

$root = $PSScriptRoot
$serverSrcFile = Join-Path $root "src\ClashMonitorServer.cs"
$appSrcFile = Join-Path $root "src\ClashMonitorApp.cs"
$icoFile = Join-Path $root "app.ico"
$exeFile = Join-Path $root "ClashMonitor.exe"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $csc)) {
    throw "未找到 .NET 编译器: $csc"
}

# 1. 生成暖陶土色 Claude 风格应用图标 (PNG-in-ICO 64x64)
$size = 64
$bmp = New-Object System.Drawing.Bitmap($size, $size)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.Clear([System.Drawing.Color]::Transparent)

# 圆角矩形背景 (#D97757)
$path = New-Object System.Drawing.Drawing2D.GraphicsPath
$r = 16
$rect = New-Object System.Drawing.Rectangle(2, 2, ($size - 4), ($size - 4))
$path.AddArc($rect.X, $rect.Y, $r * 2, $r * 2, 180, 90)
$path.AddArc($rect.Right - $r * 2, $rect.Y, $r * 2, $r * 2, 270, 90)
$path.AddArc($rect.Right - $r * 2, $rect.Bottom - $r * 2, $r * 2, $r * 2, 0, 90)
$path.AddArc($rect.X, $rect.Bottom - $r * 2, $r * 2, $r * 2, 90, 90)
$path.CloseFigure()

$brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.Point(0, 0)),
    (New-Object System.Drawing.Point($size, $size)),
    [System.Drawing.Color]::FromArgb(224, 128, 94),
    [System.Drawing.Color]::FromArgb(196, 98, 66)
)
$g.FillPath($brush, $path)

# 白色三层分流图标
$pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 3.8)
$pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
$pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

$topDiamond = [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(32, 14)),
    (New-Object System.Drawing.PointF(48, 23)),
    (New-Object System.Drawing.PointF(32, 32)),
    (New-Object System.Drawing.PointF(16, 23))
)
$g.DrawPolygon($pen, $topDiamond)

$midLine = [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(16, 33)),
    (New-Object System.Drawing.PointF(32, 42)),
    (New-Object System.Drawing.PointF(48, 33))
)
$g.DrawLines($pen, $midLine)

$botLine = [System.Drawing.PointF[]]@(
    (New-Object System.Drawing.PointF(16, 42)),
    (New-Object System.Drawing.PointF(32, 51)),
    (New-Object System.Drawing.PointF(48, 42))
)
$g.DrawLines($pen, $botLine)

$pngMs = New-Object System.IO.MemoryStream
$bmp.Save($pngMs, [System.Drawing.Imaging.ImageFormat]::Png)
$pngBytes = $pngMs.ToArray()

# 写入标准 ICO 头 + PNG 帧
$icoMs = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($icoMs)
$bw.Write([UInt16]0)   # Reserved
$bw.Write([UInt16]1)   # Type: ICO
$bw.Write([UInt16]1)   # Image count
$bw.Write([Byte]$size) # Width
$bw.Write([Byte]$size) # Height
$bw.Write([Byte]0)     # Color palette
$bw.Write([Byte]0)     # Reserved
$bw.Write([UInt16]1)   # Color planes
$bw.Write([UInt16]32)  # Bits per pixel
$bw.Write([UInt32]$pngBytes.Length)
$bw.Write([UInt32]22)  # Offset (6 + 16)
$bw.Write($pngBytes)
$bw.Flush()
[System.IO.File]::WriteAllBytes($icoFile, $icoMs.ToArray())

$pen.Dispose(); $brush.Dispose(); $path.Dispose(); $g.Dispose(); $bmp.Dispose(); $pngMs.Dispose(); $bw.Dispose(); $icoMs.Dispose()

# 2. 编译为无黑框 Windows 托盘应用 ClashMonitor.exe
$argsList = @(
    "/nologo",
    "/utf8output",
    "/codepage:65001",
    "/target:winexe",
    "/optimize+",
    "/platform:anycpu",
    "/win32icon:$icoFile",
    "/out:$exeFile",
    "/r:System.dll",
    "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:System.Web.Extensions.dll",
    "/r:System.ServiceProcess.dll",
    $serverSrcFile,
    $appSrcFile
)

Write-Output "Compiling $exeFile ..."
& $csc @argsList
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码: $LASTEXITCODE"
}
Write-Output "Build succeeded: $exeFile"
