$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$DistDir = Join-Path $Root "dist"
$AssetsDir = Join-Path $Root "assets"
$SourceLogo = Join-Path $AssetsDir "logo.png"
$Logo256 = Join-Path $AssetsDir "logo-256.png"
$AppIco = Join-Path $AssetsDir "app.ico"
$OutExe = Join-Path $DistDir "AGY-Switch.exe"

$FxDir = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$WpfDir = Join-Path $FxDir "WPF"
$Csc = Join-Path $FxDir "csc.exe"

if (-not (Test-Path $Csc)) { throw "C# compiler not found at $Csc" }
if (-not (Test-Path $DistDir)) { New-Item -ItemType Directory -Path $DistDir | Out-Null }
if (-not (Test-Path $AssetsDir)) { New-Item -ItemType Directory -Path $AssetsDir | Out-Null }
if (-not (Test-Path $SourceLogo)) { throw "Missing icon source image at $SourceLogo" }

Write-Host "Building crisp iOS Liquid Glass multi-resolution icon from assets\logo.png..." -ForegroundColor Cyan
Add-Type -AssemblyName System.Drawing

function New-SquircleCroppedBitmap {
    param([System.Drawing.Image]$Src, [int]$Size)
    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    [float]$fSize = [float]$Size
    [float]$r = [float][Math]::Max(2.0, $Size * 0.22)
    [float]$d = [float]($r * 2.0)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc([float]0, [float]0, $d, $d, [float]180, [float]90)
    $path.AddArc([float]($fSize - $d), [float]0, $d, $d, [float]270, [float]90)
    $path.AddArc([float]($fSize - $d), [float]($fSize - $d), $d, $d, [float]0, [float]90)
    $path.AddArc([float]0, [float]($fSize - $d), $d, $d, [float]90, [float]90)
    $path.CloseFigure()
    $g.SetClip($path)

    # Trim outer 18% studio white margin around the glass squircle tile so the glass icon fills the Windows .ico edge-to-edge
    $side = [Math]::Min($Src.Width, $Src.Height)
    $trim = [int][Math]::Round($side * 0.175)
    $cropSide = $side - ($trim * 2)
    $cropX = [int](($Src.Width - $cropSide) / 2)
    $cropY = [int](($Src.Height - $cropSide) / 2)
    $srcRect = New-Object System.Drawing.Rectangle($cropX, $cropY, $cropSide, $cropSide)
    $dstRect = New-Object System.Drawing.Rectangle(0, 0, $Size, $Size)
    $g.DrawImage($Src, $dstRect, $srcRect, [System.Drawing.GraphicsUnit]::Pixel)

    $path.Dispose()
    $g.Dispose()
    return $bmp
}

function Convert-BitmapToIcoDib {
    param([System.Drawing.Bitmap]$Bmp)
    $Size = $Bmp.Width
    $ms = New-Object System.IO.MemoryStream
    $dw = New-Object System.IO.BinaryWriter($ms)
    $dw.Write([UInt32]40)
    $dw.Write([Int32]$Size)
    $dw.Write([Int32]($Size * 2))
    $dw.Write([UInt16]1)
    $dw.Write([UInt16]32)
    $dw.Write([UInt32]0)
    $xorSize = $Size * $Size * 4
    $andStride = [int]([Math]::Ceiling($Size / 32.0)) * 4
    $andSize = $andStride * $Size
    $dw.Write([UInt32]($xorSize + $andSize))
    $dw.Write([Int32]0); $dw.Write([Int32]0); $dw.Write([UInt32]0); $dw.Write([UInt32]0)

    $rect = New-Object System.Drawing.Rectangle(0, 0, $Size, $Size)
    $data = $Bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $stride = $data.Stride
    $buf = New-Object byte[] ($stride * $Size)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $buf, 0, $buf.Length)
    $Bmp.UnlockBits($data)

    for ($y = $Size - 1; $y -ge 0; $y--) {
        $dw.Write($buf, $y * $stride, $Size * 4)
    }
    $andMask = New-Object byte[] $andSize
    $dw.Write($andMask)
    $dw.Flush()
    $res = $ms.ToArray()
    $dw.Dispose(); $ms.Dispose()
    return ,$res
}

$srcImg = [System.Drawing.Image]::FromFile($SourceLogo)
try {
    $bmp256 = New-SquircleCroppedBitmap -Src $srcImg -Size 256
    try {
        $bmp256.Save($Logo256, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally { $bmp256.Dispose() }

    $sizes = @(16, 24, 32, 48, 64, 128)
    $frames = @()
    foreach ($sz in $sizes) {
        $b = New-SquircleCroppedBitmap -Src $srcImg -Size $sz
        try {
            $frames += ,@($sz, (Convert-BitmapToIcoDib -Bmp $b))
        } finally { $b.Dispose() }
    }

    $icoStream = New-Object System.IO.MemoryStream
    $icoWriter = New-Object System.IO.BinaryWriter($icoStream)
    $icoWriter.Write([UInt16]0)
    $icoWriter.Write([UInt16]1)
    $icoWriter.Write([UInt16]$frames.Count)
    $offset = 6 + (16 * $frames.Count)
    foreach ($f in $frames) {
        $sz = [int]$f[0]
        $bytes = [byte[]]$f[1]
        $icoWriter.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
        $icoWriter.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
        $icoWriter.Write([byte]0)
        $icoWriter.Write([byte]0)
        $icoWriter.Write([UInt16]1)
        $icoWriter.Write([UInt16]32)
        $icoWriter.Write([UInt32]$bytes.Length)
        $icoWriter.Write([UInt32]$offset)
        $offset += $bytes.Length
    }
    foreach ($f in $frames) { $icoWriter.Write([byte[]]$f[1]) }
    $icoWriter.Flush()
    [System.IO.File]::WriteAllBytes($AppIco, $icoStream.ToArray())
    $icoWriter.Dispose(); $icoStream.Dispose()
} finally {
    $srcImg.Dispose()
}

# Remove legacy binary name if present from v0.1 build
$oldExe = Join-Path $DistDir "Antigravity-Account-Switcher.exe"
if (Test-Path $oldExe) { Remove-Item $oldExe -Force -ErrorAction SilentlyContinue }

$sources = Get-ChildItem -Path (Join-Path $Root "src") -Filter "*.cs" -Recurse | Sort-Object FullName | ForEach-Object { $_.FullName }
Write-Host ("Compiling AGY Switch (" + $sources.Count + " source files)...") -ForegroundColor Cyan

$refs = @(
    "System.dll",
    "System.Core.dll",
    "System.Drawing.dll",
    "System.Security.dll",
    "System.Web.Extensions.dll",
    "System.Windows.Forms.dll",
    "System.Xaml.dll",
    "System.Xml.dll",
    (Join-Path $WpfDir "WindowsBase.dll"),
    (Join-Path $WpfDir "PresentationCore.dll"),
    (Join-Path $WpfDir "PresentationFramework.dll")
)

$cscArgs = @(
    "/nologo",
    "/target:winexe",
    "/platform:x64",
    "/optimize+",
    "/warn:4",
    "/win32icon:$AppIco",
    "/resource:$Logo256,logo-256.png",
    "/out:$OutExe"
)
foreach ($r in $refs) { $cscArgs += "/reference:$r" }
foreach ($s in $sources) { $cscArgs += $s }

& $Csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE" }

$kb = [Math]::Round((Get-Item $OutExe).Length / 1KB, 1)
Write-Host "Built: $OutExe ($kb KB)" -ForegroundColor Green

Write-Host "Running self-tests..." -ForegroundColor Cyan
$testLog = Join-Path $env:TEMP "agyswitch-selftest-result.txt"
if (Test-Path $testLog) { Remove-Item $testLog -Force }
$proc = Start-Process -FilePath $OutExe -ArgumentList "--self-test" -Wait -PassThru -NoNewWindow
if (Test-Path $testLog) { Get-Content $testLog }
if ($proc.ExitCode -ne 0) { throw "Self-tests failed with exit code $($proc.ExitCode)" }
Write-Host "Build and all 11 self-tests succeeded." -ForegroundColor Green
