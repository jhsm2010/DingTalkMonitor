# Render a PDF with Windows.Data.Pdf and print it to a chosen printer.
param(
    [Parameter(Mandatory=$true)][string]$Path,
    [Parameter(Mandatory=$true)][string]$Printer,
    [int]$MaxWidth = 1600,
    [int]$MaxPages = 0,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
Add-Type -AssemblyName System.Drawing

$null = [Windows.Data.Pdf.PdfDocument, Windows.Data.Pdf, ContentType=WindowsRuntime]
$null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
$null = [Windows.Storage.Streams.InMemoryRandomAccessStream, Windows.Storage.Streams, ContentType=WindowsRuntime]
$null = [Windows.Storage.Streams.RandomAccessStream, Windows.Storage.Streams, ContentType=WindowsRuntime]

$asTaskOp = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
})[0]
$asTaskAction = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction'
})[0]

function Await($op, $type) {
    $t = $asTaskOp.MakeGenericMethod($type).Invoke($null, @($op))
    $t.Wait(-1) | Out-Null
    return $t.Result
}
function AwaitAction($a) {
    $t = $asTaskAction.Invoke($null, @($a))
    $t.Wait(-1) | Out-Null
}

$file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($Path)) ([Windows.Storage.StorageFile])
$pdf  = Await ([Windows.Data.Pdf.PdfDocument]::LoadFromFileAsync($file)) ([Windows.Data.Pdf.PdfDocument])

$images = @()
$totalPages = [int]$pdf.PageCount
$pageCount = if ($MaxPages -gt 0 -and $MaxPages -lt $totalPages) { $MaxPages } else { $totalPages }
for ($i = 0; $i -lt $pageCount; $i++) {
    $page = $pdf.GetPage($i)
    $opts = New-Object Windows.Data.Pdf.PdfPageRenderOptions
    $opts.DestinationWidth = [uint32]$MaxWidth
    $stream = New-Object Windows.Storage.Streams.InMemoryRandomAccessStream
    AwaitAction ($page.RenderToStreamAsync($stream, $opts))
    $netStream = [System.IO.WindowsRuntimeStreamExtensions]::AsStreamForRead($stream.GetInputStreamAt(0))
    $img = [System.Drawing.Image]::FromStream($netStream)
    $images += ,$img
    $page.Dispose()
    $stream.Dispose()
}

$pd = New-Object System.Drawing.Printing.PrintDocument
$pd.PrinterSettings.PrinterName = $Printer
if (-not $pd.PrinterSettings.IsValid) { throw "printer not valid: $Printer" }
$pd.DefaultPageSettings.Margins = New-Object System.Drawing.Printing.Margins(30, 30, 30, 30)
$pd.DocumentName = [IO.Path]::GetFileName($Path)
$script:idx = 0

$pd.add_PrintPage({
    param($sender, $e)
    $img = $script:images[$script:idx]
    $g = $e.Graphics
    $bounds = $e.MarginBounds
    $w = $bounds.Width
    $h = $bounds.Width * ($img.Height / $img.Width)
    if ($h -gt $bounds.Height) {
        $h = $bounds.Height
        $w = $bounds.Height * ($img.Width / $img.Height)
    }
    $x = $bounds.X + [int](($bounds.Width - $w) / 2)
    $y = $bounds.Y + [int](($bounds.Height - $h) / 2)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.DrawImage($img, $x, $y, [int]$w, [int]$h)
    $script:idx++
    $e.HasMorePages = ($script:idx -lt $script:images.Count)
})

if ($DryRun) {
    "dry-run pages=$pageCount size=$($images[0].Width)x$($images[0].Height) file=$(Split-Path -Leaf $Path)"
    foreach ($img in $images) { $img.Dispose() }
    exit 0
}

$pd.Print()
foreach ($img in $images) { $img.Dispose() }
"printed pages=$pageCount file=$(Split-Path -Leaf $Path) printer=$Printer"
