Add-Type -AssemblyName System.Drawing

$root   = "C:\CODE\FilmSenseStudio"
$assets = "C:\CODE\FilmSenseStudio\FilmSenseStudio\Assets"
$burstW = Join-Path $root "FS-Icon_white.png"
$burstB = Join-Path $root "FS-Icon_black.png"
$monoW  = Join-Path $root "FS-Monogram_white.png"
$monoB  = Join-Path $root "FS-Monogram_black.png"

# Draw a source image centered + contained (preserve aspect) into a w x h transparent canvas.
function Render-Png([string]$srcPath, [int]$w, [int]$h, [double]$pad, [string]$outPath) {
    $img = [System.Drawing.Image]::FromFile($srcPath)
    try {
        $bmp = New-Object System.Drawing.Bitmap($w, $h)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = 'HighQualityBicubic'
        $g.SmoothingMode     = 'HighQuality'
        $g.PixelOffsetMode   = 'HighQuality'
        $g.Clear([System.Drawing.Color]::Transparent)
        $boxW = $w * $pad; $boxH = $h * $pad
        $scale = [Math]::Min($boxW / $img.Width, $boxH / $img.Height)
        $dw = $img.Width * $scale; $dh = $img.Height * $scale
        $dx = ($w - $dw) / 2.0; $dy = ($h - $dh) / 2.0
        $g.DrawImage($img, [single]$dx, [single]$dy, [single]$dw, [single]$dh)
        $g.Dispose()
        $bmp.Save($outPath, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        Write-Host ("  {0}  ({1}x{2})" -f (Split-Path $outPath -Leaf), $w, $h)
    } finally { $img.Dispose() }
}

function Get-PngFrame([string]$srcPath, [int]$size, [double]$pad) {
    $img = [System.Drawing.Image]::FromFile($srcPath)
    try {
        $bmp = New-Object System.Drawing.Bitmap($size, $size)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = 'HighQualityBicubic'
        $g.SmoothingMode     = 'HighQuality'
        $g.PixelOffsetMode   = 'HighQuality'
        $g.Clear([System.Drawing.Color]::Transparent)
        $boxW = $size * $pad; $boxH = $size * $pad
        $scale = [Math]::Min($boxW / $img.Width, $boxH / $img.Height)
        $dw = $img.Width * $scale; $dh = $img.Height * $scale
        $dx = ($size - $dw) / 2.0; $dy = ($size - $dh) / 2.0
        $g.DrawImage($img, [single]$dx, [single]$dy, [single]$dw, [single]$dh)
        $g.Dispose()
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        # Leading comma: return the byte[] as ONE object. Without it PowerShell unrolls the array into
        # loose bytes and BinaryWriter.Write($data) writes nothing (the 108-byte header-only AppIcon.ico).
        return ,$ms.ToArray()
    } finally { $img.Dispose() }
}

function Write-Ico([string]$srcPath, [double]$pad, [int[]]$sizes, [string]$outPath) {
    $frames = @()
    foreach ($s in $sizes) { $frames += ,(Get-PngFrame $srcPath $s $pad) }
    $fs = [System.IO.File]::Create($outPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]; $data = $frames[$i]
        $bw.Write([Byte]($s % 256)); $bw.Write([Byte]($s % 256))
        $bw.Write([Byte]0); $bw.Write([Byte]0)
        $bw.Write([UInt16]1); $bw.Write([UInt16]32)
        $bw.Write([UInt32]$data.Length); $bw.Write([UInt32]$offset)
        $offset += $data.Length
    }
    foreach ($data in $frames) { $bw.Write([byte[]]$data) }
    $bw.Flush(); $fs.Close()
    Write-Host ("  {0}  (ico {1})" -f (Split-Path $outPath -Leaf), ($sizes -join ','))
}

Write-Host "Monogram (title bar, theme variants):"
Copy-Item $monoW (Join-Path $assets "FS-Monogram_white.png") -Force
Copy-Item $monoB (Join-Path $assets "FS-Monogram_black.png") -Force
Write-Host "  FS-Monogram_white.png / FS-Monogram_black.png copied"

Write-Host "Burst (start menu / taskbar / tiles):"
# Plated + dark-context surfaces use the WHITE burst; light-context surfaces use BLACK.
Render-Png $burstW 88   88   0.66 (Join-Path $assets "Square44x44Logo.scale-200.png")
Render-Png $burstW 24   24   0.92 (Join-Path $assets "Square44x44Logo.targetsize-24_altform-unplated.png")
Render-Png $burstB 48   48   0.92 (Join-Path $assets "Square44x44Logo.targetsize-48_altform-lightunplated.png")
Render-Png $burstW 300  300  0.62 (Join-Path $assets "Square150x150Logo.scale-200.png")
Render-Png $burstW 620  300  0.62 (Join-Path $assets "Wide310x150Logo.scale-200.png")
Render-Png $burstB 50   50   0.82 (Join-Path $assets "StoreLogo.png")
Render-Png $burstW 48   48   0.90 (Join-Path $assets "LockScreenLogo.scale-200.png")
Render-Png $burstW 1240 600  0.50 (Join-Path $assets "SplashScreen.scale-200.png")

Write-Host "Window .ico (burst):"
Write-Ico $burstB 0.86 @(16,32,48,64,128,256) (Join-Path $assets "AppIcon.ico")

Write-Host "DONE."
