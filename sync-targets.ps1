param([switch]$Quiet)
# Rebuild the monitor target list from every authorized organization's conversations
# (groups + direct chats), keeping the checkbox selections the user already made.
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$OutputEncoding = New-Object System.Text.UTF8Encoding($false)

$settingsFile = Join-Path $PSScriptRoot 'settings.json'
$settings = $null
if (Test-Path -LiteralPath $settingsFile) {
    try { $settings = [IO.File]::ReadAllText($settingsFile) | ConvertFrom-Json } catch { }
}
$oldTargets = @()
if ($settings -and $settings.targets) { $oldTargets = @($settings.targets) }

$flags = @{}
foreach ($t in $oldTargets) {
    if (-not $t.id) { continue }
    $pr = $null
    if ($t.PSObject.Properties.Name -contains 'print') { $pr = [bool]$t.print }
    else { $pr = [bool]$t.monitor }
    $dl = $false
    if ($t.PSObject.Properties.Name -contains 'download') { $dl = [bool]$t.download }
    $rec0 = @{ monitor = [bool]$t.monitor; popup = [bool]$t.popup; print = $pr; download = $dl; userSet = [bool]$t.userSet; profile = $t.profile; corp = $t.corp }
    $flags[$t.id] = $rec0
    if ($t.profile) { $flags[[string]$t.profile + '::' + $t.id] = $rec0 }
}

# Checked state remembered across logout / re-login / account switch.
# Keys are "<profile>::<conversationId>"; a bare conversation id still matches as a fallback.
$memory = @{}
$memFile = Join-Path $PSScriptRoot 'selection.json'
if (Test-Path -LiteralPath $memFile) {
    try {
        $raw = [IO.File]::ReadAllText($memFile) | ConvertFrom-Json
        foreach ($prop in $raw.PSObject.Properties) { $memory[$prop.Name] = $prop.Value }
    } catch { }
}

$dws = 'dws'
if (-not (Get-Command $dws -ErrorAction SilentlyContinue)) {
    $bundled = Join-Path (Split-Path $PSScriptRoot) 'bin\dws.exe'
    if (Test-Path -LiteralPath $bundled) { $dws = $bundled }
}

# Which organizations take part: the switches in settings, else every authorized profile.
$orgs = @()
try {
    $rawProfiles = & $dws profile list -f json 2>$null
    if ($rawProfiles) {
        $pdata = ($rawProfiles -join "`n") | ConvertFrom-Json
        $switches = @{}
        if ($settings -and $settings.orgs) {
            foreach ($o in @($settings.orgs)) {
                if ($o.profile) { $switches[$o.profile] = $(if ($null -ne $o.enabled) { [bool]$o.enabled } else { $true }) }
            }
        }
        foreach ($p in @($pdata.profiles)) {
            if (-not $p.profile) { continue }
            if ($p.status -and $p.status -ne 'active') { continue }
            $on = $true
            if ($switches.ContainsKey($p.profile)) { $on = $switches[$p.profile] }
            if (-not $on) { continue }
            $orgs += [pscustomobject]@{ profile = $p.profile; corpId = $p.corpId; corpName = $p.corpName; userName = $p.userName }
        }
    }
} catch { }

$list = @()
$seen = @{}
foreach ($org in $orgs) {
    try {
        # One call returns both group chats and direct (p2p) chats.
        $raw = & $dws --profile $org.profile chat +chat-list --types 'group,p2p' --page-size 100 -f json 2>$null
        if (-not $raw) { continue }
        $data = ($raw -join "`n") | ConvertFrom-Json
        foreach ($c in @($data.chats)) {
            if (-not $c) { continue }
            $id = $c.openConversationId
            if (-not $id) { continue }
            $key = $org.profile + '::' + $id
            if ($seen.ContainsKey($key)) { continue }
            $seen[$key] = $true
            $kind = 'group'
            if ($c.conversationType -eq 'direct' -or $c.chatMode -eq 'p2p') { $kind = 'user' }
            $count = 0
            if ($flags.ContainsKey($id) -and $flags[$id].members) { $count = $flags[$id].members }
            $list += [pscustomobject]@{ id=$id; name=$c.name; kind=$kind; memberCount=$count; profile=$org.profile; corp=$org.corpName }
        }
    } catch { }
}

# Keep conversations added earlier (e.g. a direct chat the list omits) inside their own org.
# Conversations from an org that is no longer authorized are dropped; their ticks stay in selection.json.
$activeProfiles = @{}
foreach ($o in $orgs) { $activeProfiles[$o.profile] = $true }
foreach ($t in $oldTargets) {
    if (-not $t.id) { continue }
    $prof = $t.profile
    if (-not $prof -and $orgs.Count -eq 1) { $prof = $orgs[0].profile }
    if (-not $prof -or -not $activeProfiles.ContainsKey($prof)) { continue }
    $key = $prof + '::' + $t.id
    if ($seen.ContainsKey($key)) { continue }
    $seen[$key] = $true
    $corp = $t.corp
    if (-not $corp) {
        foreach ($o in $orgs) { if ($o.profile -eq $prof) { $corp = $o.corpName } }
    }
    $list += [pscustomobject]@{ id=$t.id; name=$t.name; kind=$t.kind; memberCount=$t.memberCount; profile=$prof; corp=$corp }
}

$out = @()
foreach ($item in $list) {
    # Order of precedence: remembered choice > explicit UI choice > default (monitor everything).
    $rec = $null
    $key = $item.profile + '::' + $item.id
    if ($memory.ContainsKey($key)) { $rec = $memory[$key] }
    elseif ($memory.ContainsKey($item.id)) { $rec = $memory[$item.id] }

    $m = $true; $p = $false; $pr = $false; $dl = $false; $usr = $false
    $ui = $null
    if ($flags.ContainsKey($key)) { $ui = $flags[$key] }
    elseif ($flags.ContainsKey($item.id)) { $ui = $flags[$item.id] }
    # The checkboxes the user last touched live in settings.targets, so they win over the older
    # remembered copy. Reading memory first made the two files fight and flip flags forever.
    if ($ui -and $ui.userSet) {
        $m = [bool]$ui.monitor; $p = [bool]$ui.popup; $pr = [bool]$ui.print; $dl = [bool]$ui.download; $usr = $true
    } elseif ($rec) {
        $m = [bool]$rec.monitor; $p = [bool]$rec.popup; $pr = [bool]$rec.print
        if ($rec.PSObject.Properties.Name -contains 'download') { $dl = [bool]$rec.download }
        $usr = $true
    } elseif ($ui) {
        $p = $ui.popup; $pr = $ui.print; $dl = $ui.download; $usr = $ui.userSet
        if ($usr) { $m = $ui.monitor } else { $m = $true }
    }
    $out += [pscustomobject]@{ id=$item.id; name=$item.name; kind=$item.kind; memberCount=$item.memberCount; profile=$item.profile; corp=$item.corp; monitor=$m; popup=$p; print=$pr; download=$dl; userSet=$usr }
}

# Only the target list changes here — every other setting is written back untouched.
if ($null -eq $settings) { $settings = [pscustomobject]@{} }
if ($settings.PSObject.Properties.Name -contains 'targets') { $settings.targets = @($out) }
else { $settings | Add-Member -NotePropertyName targets -NotePropertyValue @($out) -Force }
[IO.File]::WriteAllText($settingsFile, ($settings | ConvertTo-Json -Depth 8), (New-Object System.Text.UTF8Encoding($false)))
if (-not $Quiet) { "targets written: " + $out.Count + " from " + $orgs.Count + " org(s)" }
