param([switch]$NoStop)
$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent (Split-Path -Parent $PSCommandPath)
$build = Join-Path $dir 'build'
$libs = Join-Path $dir 'libs'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$out = Join-Path $dir 'DingTalkMonitor.exe'
$dws = (Get-Command dws).Source

if (-not $NoStop) {
    Get-Process -Name DingTalkMonitor -ErrorAction SilentlyContinue | Stop-Process -Force
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object { $_.CommandLine -like '*monitor.ps1*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 2
}

$cargs = @(
    '/nologo', '/target:winexe', '/platform:anycpu', '/optimize+',
    "/out:$out", "/win32icon:$build\app.ico",
    "/resource:$dir\ui\index.html,ui.html",
    "/resource:$libs\WebView2Loader.dll,WebView2Loader.dll",
    "/resource:$libs\Microsoft.Web.WebView2.Core.dll,Microsoft.Web.WebView2.Core.dll",
    "/resource:$libs\Microsoft.Web.WebView2.WinForms.dll,Microsoft.Web.WebView2.WinForms.dll",
    "/resource:$dir\monitor.ps1,monitor.ps1",
    "/resource:$dir\print-pdf.ps1,print-pdf.ps1",
    "/resource:$dir\print-image.ps1,print-image.ps1",
    "/resource:$dir\print-office.ps1,print-office.ps1",
    "/resource:$dir\sync-targets.ps1,sync-targets.ps1",
    "/resource:$dws,dws.exe",
    "/reference:$libs\Microsoft.Web.WebView2.Core.dll",
    "/reference:$libs\Microsoft.Web.WebView2.WinForms.dll",
    '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.Web.Extensions.dll',
    '/reference:System.Management.dll',
    "$build\Host.cs"
)
& $csc $cargs
Write-Output "compile_exit=$LASTEXITCODE"
if ($LASTEXITCODE -ne 0) { exit 1 }
Write-Output ("size=" + (Get-Item $out).Length)
