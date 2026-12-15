<#
.SYNOPSIS
    Renders the hyperward mark (assets\hyperward-mark.svg) into the GUI's multi-size Windows icon.

.DESCRIPTION
    Reads the <path> elements of the two SVG sources and draws them with WPF, so the icon needs no tool beyond Windows PowerShell.
    Sizes 16, 20 and 24 come from assets\hyperward-mark-small.svg, which is drawn on a 16 pixel grid; 32, 40, 48, 64 and 256 come
    from assets\hyperward-mark.svg. The sources may hold only <path> elements with a fill, an optional fill-rule and absolute or
    relative path data, which is all this script understands. It changes nothing on the host but the file it writes.

.PARAMETER Destination
    The .ico file to write. Default: src\HyperWard.Gui\Assets\hyperward.ico.

.PARAMETER PreviewDirectory
    When given, each size is also written there as a PNG, to look at. Keep it outside the repository.
#>
[CmdletBinding()]
param(
    [string]$Destination,
    [string]$PreviewDirectory
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase

$root = Split-Path -Parent $PSScriptRoot
if (-not $Destination) { $Destination = Join-Path $root 'src\HyperWard.Gui\Assets\hyperward.ico' }

function Read-Mark([string]$path) {
    [xml]$svg = Get-Content -LiteralPath $path -Raw
    $box = $svg.svg.viewBox -split '\s+'
    $shapes = foreach ($node in $svg.svg.path) {
        $geometry = [System.Windows.Media.Geometry]::Parse($node.d).Clone()
        if ($node.'fill-rule' -ne 'evenodd') { $geometry.FillRule = [System.Windows.Media.FillRule]::Nonzero }
        $brush = New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.ColorConverter]::ConvertFromString($node.fill))
        [pscustomobject]@{ Geometry = $geometry; Brush = $brush }
    }
    [pscustomobject]@{ Size = [double]$box[2]; Shapes = @($shapes) }
}

function Render-Mark($mark, [int]$pixels) {
    $visual = New-Object System.Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    $scale = $pixels / $mark.Size
    $context.PushTransform((New-Object System.Windows.Media.ScaleTransform $scale, $scale))
    foreach ($shape in $mark.Shapes) { $context.DrawGeometry($shape.Brush, $null, $shape.Geometry) }
    $context.Pop()
    $context.Close()
    $bitmap = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $pixels, $pixels, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)

    # Straight alpha, which is what an icon holds.
    New-Object System.Windows.Media.Imaging.FormatConvertedBitmap $bitmap, ([System.Windows.Media.PixelFormats]::Bgra32), $null, 0
}

function ConvertTo-Png($bitmap) {
    $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = New-Object System.IO.MemoryStream
    $encoder.Save($stream)
    , $stream.ToArray()
}

# A 32-bit device-independent bitmap as an icon holds it: the header says twice the height, the rows run bottom-up, and a
# one-bit mask (all zero, the alpha channel decides) follows.
function ConvertTo-IconBitmap($bitmap, [int]$pixels) {
    $stride = $pixels * 4
    $rows = New-Object byte[] ($stride * $pixels)
    $bitmap.CopyPixels($rows, $stride, 0)
    $maskStride = [int]([math]::Ceiling($pixels / 32.0) * 4)
    $stream = New-Object System.IO.MemoryStream
    $writer = New-Object System.IO.BinaryWriter $stream
    $writer.Write([uint32]40); $writer.Write([int32]$pixels); $writer.Write([int32]($pixels * 2))
    $writer.Write([uint16]1); $writer.Write([uint16]32); $writer.Write([uint32]0)
    $writer.Write([uint32]($rows.Length + $maskStride * $pixels))
    $writer.Write([int32]0); $writer.Write([int32]0); $writer.Write([uint32]0); $writer.Write([uint32]0)
    for ($y = $pixels - 1; $y -ge 0; $y--) { $writer.Write($rows, $y * $stride, $stride) }
    $writer.Write((New-Object byte[] ($maskStride * $pixels)))
    $writer.Flush()
    , $stream.ToArray()
}

$large = Read-Mark (Join-Path $root 'assets\hyperward-mark.svg')
$small = Read-Mark (Join-Path $root 'assets\hyperward-mark-small.svg')
$images = foreach ($pixels in 16, 20, 24, 32, 40, 48, 64, 256) {
    $source = if ($pixels -le 24) { $small } else { $large }
    $bitmap = Render-Mark $source $pixels
    if ($PreviewDirectory) {
        $null = New-Item -ItemType Directory -Force -Path $PreviewDirectory
        [System.IO.File]::WriteAllBytes((Join-Path $PreviewDirectory "hyperward-$pixels.png"), (ConvertTo-Png $bitmap))
    }

    # The 256 pixel image is stored as PNG, the others as bitmaps, the way Windows writes its own icons.
    $data = if ($pixels -eq 256) { ConvertTo-Png $bitmap } else { ConvertTo-IconBitmap $bitmap $pixels }
    [pscustomobject]@{ Pixels = $pixels; Data = $data }
}

$images = @($images)
$file = New-Object System.IO.MemoryStream
$out = New-Object System.IO.BinaryWriter $file
$out.Write([uint16]0); $out.Write([uint16]1); $out.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($image in $images) {
    $edge = if ($image.Pixels -ge 256) { 0 } else { $image.Pixels }
    $out.Write([byte]$edge); $out.Write([byte]$edge); $out.Write([byte]0); $out.Write([byte]0)
    $out.Write([uint16]1); $out.Write([uint16]32)
    $out.Write([uint32]$image.Data.Length); $out.Write([uint32]$offset)
    $offset += $image.Data.Length
}
foreach ($image in $images) { $out.Write([byte[]]$image.Data) }
$out.Flush()
$null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Destination)
[System.IO.File]::WriteAllBytes($Destination, $file.ToArray())
"Wrote $Destination ($($file.Length) bytes, sizes $(($images | ForEach-Object Pixels) -join ', '))."
