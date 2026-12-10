[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$branding = Join-Path $PSScriptRoot 'branding'
$pictures = Join-Path $PSScriptRoot 'payload/Program/Assets/Pictures'
[void](New-Item -ItemType Directory -Path $branding, $pictures -Force)

function Write-DemoImage([string]$File, [int]$Width, [int]$Height, [bool]$Banner) {
    $bitmap = [Drawing.Bitmap]::new($Width, $Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $background = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#13172A'))
    $accent = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#7C6CFF'))
    $mint = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#6EE7C3'))
    $white = [Drawing.SolidBrush]::new([Drawing.Color]::White)
    $muted = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#C7CEE6'))
    $font = [Drawing.Font]::new('Segoe UI', 42, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
    $small = [Drawing.Font]::new('Segoe UI', 22, [Drawing.FontStyle]::Regular, [Drawing.GraphicsUnit]::Pixel)
    try {
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.FillRectangle($background, 0, 0, $Width, $Height)
        $side = if ($Banner) { 104 } else { [int]($Width * 0.65) }
        $left = if ($Banner) { 32 } else { [int](($Width - $side) / 2) }
        $top = if ($Banner) { 32 } else { [int](($Height - $side) / 2) }
        $graphics.FillRectangle($accent, $left, $top, $side, $side)
        $inset = [int]($side * 0.18)
        $graphics.FillRectangle($white, $left + $inset, $top + $inset, [int]($side * 0.2), [int]($side * 0.64))
        $graphics.FillRectangle($mint, $left + [int]($side * 0.52), $top + $inset, [int]($side * 0.3), [int]($side * 0.28))
        $graphics.FillRectangle($white, $left + [int]($side * 0.52), $top + [int]($side * 0.54), [int]($side * 0.3), [int]($side * 0.28))
        if ($Banner) {
            $graphics.DrawString('InstallerBuilder', $font, $white, 30, 178)
            $graphics.DrawString('FULL DEMO', $small, $mint, 32, 242)
            $graphics.DrawString('Program / Docs / Saves', $small, $muted, 32, 278)
        }
        $bitmap.Save($File, [Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $small.Dispose(); $font.Dispose(); $muted.Dispose(); $white.Dispose(); $mint.Dispose(); $accent.Dispose(); $background.Dispose()
        $graphics.Dispose(); $bitmap.Dispose()
    }
}

Write-DemoImage (Join-Path $branding 'banner.png') 480 360 $true
Write-DemoImage (Join-Path $branding 'logo.png') 128 128 $false
$iconPng = Join-Path $pictures 'demo-mark.png'
Write-DemoImage $iconPng 256 256 $false
# A standard 256px PNG-compressed ICO; no GDI icon handles or temporary files.
$png = [IO.File]::ReadAllBytes($iconPng)
$stream = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($stream)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]1)
    $writer.Write([byte]0); $writer.Write([byte]0); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32); $writer.Write([uint32]$png.Length); $writer.Write([uint32]22)
    $writer.Write($png); $writer.Flush()
    [IO.File]::WriteAllBytes((Join-Path $branding 'setup.ico'), $stream.ToArray())
}
finally { $writer.Dispose(); $stream.Dispose() }
Write-Output 'Demo banner, logo, nested PNG and setup icon generated.'
