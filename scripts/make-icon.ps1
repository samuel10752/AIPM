# Gera o AIPM.ico a partir de um PNG quadrado (preferência: 256x256).
#
# Uso: .\scripts\make-icon.ps1 [-Source assets\logo-256.png] [-Target src\AIPM.Desktop\Assets\AIPM.ico]
#
# Por que existe: o .ico antigo tinha a marca "AI" nos tamanhos grandes e só o
# quadrado azul nos pequenos — na lista de inicialização do Windows, que usa
# 16/20/24 px, o AIPM aparecia como um quadrado azul vazio. Aqui todos os
# tamanhos saem do mesmo desenho, com reamostragem de qualidade, incluindo 20 e
# 40 px (125% e 200% de escala, que é o caso desta máquina).

param(
    [string]$Source,
    [string]$Target = (Join-Path $PSScriptRoot '..\src\AIPM.Desktop\Assets\AIPM.ico')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

if (-not $Source) {
    $Source = Join-Path $env:TEMP 'aipm-ico-source.png'
}

# Tamanhos que o Windows usa: lista de inicialização, bandeja, Alt+Tab, Explorer.
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256

$img = [System.Drawing.Image][System.Drawing.Bitmap]::FromFile((Resolve-Path $Source))
if ($img.Width -ne $img.Height) { throw "A imagem de origem precisa ser quadrada (é $($img.Width)x$($img.Height))." }

$frames = @()
foreach ($size in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.DrawImage($img, 0, 0, $size, $size)
    $g.Dispose()

    $stream = New-Object System.IO.MemoryStream
    $bmp.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $frames += ,@($size, $stream.ToArray())
    $bmp.Dispose(); $stream.Dispose()
}
$img.Dispose()

$out = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $out
$writer.Write([UInt16]0)              # reservado
$writer.Write([UInt16]1)              # tipo 1 = ícone
$writer.Write([UInt16]$frames.Count)

$offset = 6 + 16 * $frames.Count
foreach ($frame in $frames) {
    $size = $frame[0]
    $bytes = $frame[1]
    # 256 é gravado como 0 nos campos de largura/altura.
    $dim = if ($size -ge 256) { 0 } else { $size }
    $writer.Write([Byte]$dim)         # largura
    $writer.Write([Byte]$dim)         # altura
    $writer.Write([Byte]0)            # cores na paleta
    $writer.Write([Byte]0)            # reservado
    $writer.Write([UInt16]1)          # planos
    $writer.Write([UInt16]32)         # bits por pixel
    $writer.Write([UInt32]$bytes.Length)
    $writer.Write([UInt32]$offset)
    $offset += $bytes.Length
}
foreach ($frame in $frames) { $writer.Write([Byte[]]$frame[1]) }
$writer.Flush()

$targetPath = [System.IO.Path]::GetFullPath($Target)
[System.IO.File]::WriteAllBytes($targetPath, $out.ToArray())
$writer.Dispose(); $out.Dispose()

Write-Host ("Ícone gerado: {0} ({1} tamanhos: {2})" -f $targetPath, $frames.Count, ($sizes -join ', '))
