param([switch]$Quiet)
# Rebuild the monitor target list from DingTalk conversations (groups + direct chats),
# keeping the checkbox selections the user already made.
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$OutputEncoding = New-Object System.Text.UTF8Encoding($false)

$settingsFile = Join-Path $PSScriptRoot 'settings.json'
$settings = $null
if (Test-Path -LiteralPath $settingsFile) {
    try { $settings = [IO.File]::ReadAllText($settingsFile) | ConvertFrom-Json } catch { }
}
$printer = ''
$printExt = @()
$oldTargets = @()
if ($settings) {
    if ($settings.printer) { $printer = $settings.printer }
    if ($settings.printExt) { $printExt = @($settings.printExt) }
    if ($settings.targets) { $oldTargets = @($settings.targets) }
}

$flags = @{}
foreach ($t in $oldTargets) {
    if (-not $t.id) { continue }
    $m = [bool]$t.monitor
    $p = [bool]$t.popup
    $pr = $null
    if ($t.PSObject.Properties.Name -contains 'print') { $pr = [bool]$t.print }
    else { $pr = [bool]$m }
    $flags[$t.id] = @{ monitor = $m; popup = $p; print = $pr; kind = $t.kind; members = $t.memberCount; userSet = [bool]$t.userSet }
}

$dws = 'dws'
if (-not (Get-Command $dws -ErrorAction SilentlyContinue)) {
    $bundled = Join-Path (Split-Path $PSScriptRoot) 'bin\dws.exe'
    if (Test-Path -LiteralPath $bundled) { $dws = $bundled }
}

$list = @()
$seenIds = @{}
try {
    # One call returns both group chats and direct (p2p) chats.
    $raw = & $dws chat +chat-list --types 'group,p2p' --page-size 100 -f json 2>$null
    if ($raw) {
        $data = ($raw -join "`n") | ConvertFrom-Json
        foreach ($c in @($data.chats)) {
            if (-not $c) { continue }
            $id = $c.openConversationId
            if (-not $id -or $seenIds.ContainsKey($id)) { continue }
            $seenIds[$id] = $true
            $kind = 'group'
            if ($c.conversationType -eq 'direct' -or $c.chatMode -eq 'p2p') { $kind = 'user' }
            $count = 0
            if ($flags.ContainsKey($id) -and $flags[$id].members) { $count = $flags[$id].members }
            $list += [pscustomobject]@{ id=$id; name=$c.name; kind=$kind; memberCount=$count }
        }
    }
} catch { }

# Keep previously added direct chats even if the conversation list omits them.
foreach ($t in $oldTargets) {
    if ($t.id -and -not $seenIds.ContainsKey($t.id)) {
        $seenIds[$t.id] = $true
        $list += [pscustomobject]@{ id=$t.id; name=$t.name; kind=$t.kind; memberCount=$t.memberCount }
    }
}

$out = @()
foreach ($item in $list) {
    # Everyone is monitored by default; only an explicit switch-off in the UI is kept.
    $m = $true; $p = $false; $pr = $false; $usr = $false
    if ($flags.ContainsKey($item.id)) {
        $p = $flags[$item.id].popup; $pr = $flags[$item.id].print; $usr = $flags[$item.id].userSet
        if ($usr) { $m = $flags[$item.id].monitor } else { $m = $true }
    }
    $out += [pscustomobject]@{ id=$item.id; name=$item.name; kind=$item.kind; memberCount=$item.memberCount; monitor=$m; popup=$p; print=$pr; userSet=$usr }
}

# Only the target list changes here — every other setting is written back untouched.
if ($null -eq $settings) { $settings = [pscustomobject]@{} }
if ($settings.PSObject.Properties.Name -contains 'targets') { $settings.targets = @($out) }
else { $settings | Add-Member -NotePropertyName targets -NotePropertyValue @($out) -Force }
[IO.File]::WriteAllText($settingsFile, ($settings | ConvertTo-Json -Depth 8), (New-Object System.Text.UTF8Encoding($false)))
if (-not $Quiet) { "targets written: " + $out.Count }
