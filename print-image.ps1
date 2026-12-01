# Print a picture (jpg/png/bmp/gif/tif/webp) to a chosen printer, scaled to fit the page.
param(
    [Parameter(Mandatory=$true)][string]$Path,
    [Parameter(Mandatory=$true)][string]$Printer,
    [switch]$DryRun
)

[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

# Load every frame of the picture. Multi-page TIFF and animated GIF keep all frames.
function Load-Frames([string]$file) {
    $frames = @()

    try {
        $src = [System.Drawing.Image]::FromFile($file)
        try {
            $dim = $null
            if ($src.FrameDimensionsList.Length -gt 0) {
                $dim = New-Object System.Drawing.Imaging.FrameDimension($src.FrameDimensionsList[0])
            }
            $count = 1
            if ($dim) { $count = $src.GetFrameCount($dim) }
            for ($i = 0; $i -lt $count; $i++) {
                if ($dim) { $src.SelectActiveFrame($dim, $i) | Out-Null }
                $frames += (New-Object System.Drawing.Bitmap($src))
            }
        } finally { $src.Dispose() }
        if ($frames.Count -gt 0) { return ,$frames }
    } catch { }

    # Fallback for formats System.Drawing does not read (webp and friends): decode with WIC.
    Add-Type -AssemblyName PresentationCore
    $decoder = [System.Windows.Media.Imaging.BitmapDecoder]::Create(
        (New-Object System.Uri($file)),
        [System.Windows.Media.Imaging.BitmapCreateOptions]::None,
        [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad)
    foreach ($frame in $decoder.Frames) {
        $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
        $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($frame))
        $ms = New-Object System.IO.MemoryStream
        $encoder.Save($ms)
        $ms.Position = 0
        $frames += (New-Object System.Drawing.Bitmap($ms))
        $ms.Dispose()
    }
    if ($frames.Count -eq 0) { throw "cannot decode picture: $file" }
    return ,$frames
}

$images = Load-Frames $Path

$pd = New-Object System.Drawing.Printing.PrintDocument
$pd.PrinterSettings.PrinterName = $Printer
if (-not $pd.PrinterSettings.IsValid) { throw "printer not valid: $Printer" }
$pd.DefaultPageSettings.Margins = New-Object System.Drawing.Printing.Margins(20, 20, 20, 20)
$pd.DocumentName = [IO.Path]::GetFileName($Path)
$script:idx = 0

$pd.add_PrintPage({
    param($sender, $e)
    $img = $script:images[$script:idx]
    $g = $e.Graphics
    $bounds = $e.MarginBounds
    $w = [double]$bounds.Width
    $h = $w * ($img.Height / $img.Width)
    if ($h -gt $bounds.Height) {
        $h = [double]$bounds.Height
        $w = $h * ($img.Width / $img.Height)
    }
    $x = $bounds.X + [int](($bounds.Width - $w) / 2)
    $y = $bounds.Y + [int](($bounds.Height - $h) / 2)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.DrawImage($img, $x, $y, [int]$w, [int]$h)
    $script:idx++
    $e.HasMorePages = ($script:idx -lt $script:images.Count)
})

if ($DryRun) {
    "dry-run frames=$($images.Count) size=$($images[0].Width)x$($images[0].Height) file=$(Split-Path -Leaf $Path)"
    foreach ($img in $images) { $img.Dispose() }
    exit 0
}

$pd.Print()
$count = $images.Count
foreach ($img in $images) { $img.Dispose() }
"printed pages=$count file=$(Split-Path -Leaf $Path) printer=$Printer"
