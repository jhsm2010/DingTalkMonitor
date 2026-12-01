# Print doc/docx/xls/xlsx/ppt/pptx (and wps/et/dps) through WPS COM.
# If -Printer is given and differs from the system default, the default printer is switched temporarily.
param(
    [Parameter(Mandatory=$true)][string]$Path,
    [string]$Printer
)
$ErrorActionPreference = 'Stop'
$ext = [IO.Path]::GetExtension($Path).ToLower()
$resolved = (Resolve-Path -LiteralPath $Path).Path

function Get-DefaultPrinterName {
    $d = Get-CimInstance Win32_Printer | Where-Object { $_.Default -eq $true } | Select-Object -First 1
    if ($d) { return $d.Name }
    return $null
}

$original = Get-DefaultPrinterName
$switched = $false
if ($Printer -and $Printer -ne $original) {
    $target = Get-CimInstance Win32_Printer -Filter ("Name='" + ($Printer -replace "'", "''") + "'")
    if (-not $target) { throw "printer not found: $Printer" }
    $target | Invoke-CimMethod -MethodName SetDefault | Out-Null
    $switched = $true
}

try {
    switch ($ext) {
        { $_ -in '.doc', '.docx', '.rtf', '.wps', '.txt' } {
            $app = $null
            try {
                $app = New-Object -ComObject KWPS.Application
                $app.Visible = $false
                $app.DisplayAlerts = 0
                $doc = $app.Documents.Open($resolved, $false, $true)
                $doc.PrintOut()
                $doc.Close(0)
                "printed doc: $(Split-Path -Leaf $Path)"
            } finally { if ($app) { $app.Quit() } }
        }
        { $_ -in '.xls', '.xlsx', '.xlsm', '.et', '.csv' } {
            $app = $null
            try {
                $app = New-Object -ComObject KET.Application
                $app.Visible = $false
                $app.DisplayAlerts = $false
                $wb = $app.Workbooks.Open($resolved, 0, $true)
                $wb.PrintOut()
                $wb.Close($false)
                "printed workbook: $(Split-Path -Leaf $Path)"
            } finally { if ($app) { $app.Quit() } }
        }
        { $_ -in '.ppt', '.pptx', '.dps' } {
            $app = $null
            try {
                $app = New-Object -ComObject KWPP.Application
                $pres = $app.Presentations.Open($resolved, $true, $false, $false)
                $pres.PrintOut()
                $pres.Close()
                "printed presentation: $(Split-Path -Leaf $Path)"
            } finally { if ($app) { $app.Quit() } }
        }
        default { throw "unsupported extension: $ext" }
    }
} finally {
    if ($switched -and $original) {
        $back = Get-CimInstance Win32_Printer -Filter ("Name='" + ($original -replace "'", "''") + "'")
        if ($back) { $back | Invoke-CimMethod -MethodName SetDefault | Out-Null }
    }
}