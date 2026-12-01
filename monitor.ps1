[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$OutputEncoding = New-Object System.Text.UTF8Encoding($false)
# DingTalk watcher: polls the conversations selected in settings.json,
# pops a desktop notice for those marked "popup", and auto-prints documents
# received in groups.
# Sender id of the signed-in account; resolved at runtime so no personal id is stored here.
$MyId     = ''
$Log      = Join-Path $PSScriptRoot 'watch.log'
$DlDir    = Join-Path $PSScriptRoot 'downloads'
$HistFile = Join-Path $PSScriptRoot 'print-history.json'
$StateDir = Join-Path $PSScriptRoot 'state'
$SettingsFile = Join-Path $PSScriptRoot 'settings.json'
$ImageExt = @('.jpg', '.jpeg', '.png', '.bmp', '.gif', '.tif', '.tiff', '.webp')
$DefaultPrintExt = @('.pdf', '.doc', '.docx', '.xls', '.xlsx', '.xlsm', '.ppt', '.pptx', '.dps', '.et', '.wps', '.rtf', '.csv', '.txt') + $ImageExt
$DefaultDownloadExt = @('.pdf', '.doc', '.docx', '.xls', '.xlsx', '.ppt', '.pptx', '.wps', '.et', '.dps', '.rtf', '.csv', '.txt', '.zip', '.rar', '.7z', '.jpg', '.jpeg', '.png', '.bmp', '.gif')

function Get-PrintExt($settings) {
    $list = @()
    if ($settings -and $settings.printExt) { $list = @($settings.printExt) }
    $list = @($list | Where-Object { $_ } | ForEach-Object { ([string]$_).ToLower() })
    if ($list.Count -eq 0) { return $DefaultPrintExt }
    return $list
}

function Get-DownloadExt($settings) {
    $list = @()
    if ($settings -and $settings.downloadExt) { $list = @($settings.downloadExt) }
    $list = @($list | Where-Object { $_ } | ForEach-Object { ([string]$_).ToLower() })
    if ($list.Count -eq 0) { return $DefaultDownloadExt }
    return $list
}

function Get-DownloadDir($settings) {
    $dir = ''
    if ($settings -and $settings.downloadDir) { $dir = [string]$settings.downloadDir }
    if (-not $dir) {
        # Everything DingTalk-related is collected under Downloads\DingTalk\<account>\...
        $dir = Join-Path (Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Downloads') 'DingTalk'
    }
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    return $dir
}

# One log per signed-in account, so switching accounts never shows another account's history.
function Get-LogPath($settings) {
    $acct = ''
    if ($settings -and $settings.account) { $acct = [string]$settings.account }
    $slug = ($acct -replace '[^\w\u4e00-\u9fa5]', '').Trim()
    if ($slug) { return (Join-Path $PSScriptRoot ('watch-' + $slug + '.log')) }
    return (Join-Path $PSScriptRoot 'watch.log')
}

function Get-PollSeconds($settings) {
    $n = 10
    if ($settings) {
        if ($settings.PSObject.Properties.Name -contains 'pollSeconds' -and $settings.pollSeconds) {
            try { $n = [int]$settings.pollSeconds } catch { $n = 10 }
        }
    }
    if ($n -lt 5) { $n = 5 }
    if ($n -gt 600) { $n = 600 }
    return $n
}

# Files are filed as <root>\<account>\<conversation>\<yyyy-MM-dd>\<name>, so one account's
# downloads never mix with another's and each day stays separate.
function Get-ArchiveDir($root, $settings, $conversation, $day, $org) {
    $acct = ''
    if ($settings -and $settings.account) { $acct = [string]$settings.account }
    if (-not $acct) { $acct = '未登录账户' }
    $safeAcct = ($acct -replace '[\\/:*?"<>|]', '_').Trim()
    $safeConv = ([string]$conversation -replace '[\\/:*?"<>|]', '_').Trim()
    if (-not $safeConv) { $safeConv = '未命名会话' }
    $parent = Join-Path $root $safeAcct
    $safeOrg = ([string]$org -replace '[\\/:*?"<>|]', '_').Trim()
    if ($safeOrg -and $safeOrg -ne $safeConv) { $parent = Join-Path $parent $safeOrg }
    $dir = Join-Path (Join-Path $parent $safeConv) $day
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    return $dir
}

if (-not (Test-Path -LiteralPath $DlDir)) { New-Item -ItemType Directory -Path $DlDir -Force | Out-Null }
if (-not (Test-Path -LiteralPath $StateDir)) { New-Item -ItemType Directory -Path $StateDir -Force | Out-Null }

function Read-Settings {
    if (Test-Path -LiteralPath $SettingsFile) {
        try { return ([IO.File]::ReadAllText($SettingsFile) | ConvertFrom-Json) } catch { }
    }
    return $null
}

function Get-ConfiguredPrinter {
    $s = Read-Settings
    $name = ''
    if ($s -and $s.printer) { $name = $s.printer }
    if (-not $name) {
        $d = Get-CimInstance Win32_Printer | Where-Object { $_.Default -eq $true } | Select-Object -First 1
        if ($d) { $name = $d.Name }
    }
    return $name
}

function Get-StatePath($id) {
    $safe = ($id -replace '[^0-9A-Za-z]', '_')
    return (Join-Path $StateDir ($safe + '.json'))
}

function Get-State($path, $id) {
    if (Test-Path -LiteralPath $path) {
        try { return ([IO.File]::ReadAllText($path) | ConvertFrom-Json) } catch { }
    }
    return [pscustomobject]@{ lastTime = (Get-Date).AddHours(-1).ToString('yyyy-MM-dd HH:mm:ss'); lastIds = @() }
}

function Save-State($path, $lastTime, $ids) {
    $obj = [pscustomobject]@{ lastTime = $lastTime; lastIds = @($ids) }
    [IO.File]::WriteAllText($path, ($obj | ConvertTo-Json -Depth 4), (New-Object System.Text.UTF8Encoding($false)))
}

function Write-Log($msg) {
    try { Add-Content -LiteralPath $script:Log -Value ("[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg) -Encoding UTF8 } catch { }
}

# Message history is a map: id -> @{ print = $true/false; download = $true/false }.
# Older versions stored a plain array, which only ever meant "printed"; those records are
# treated as not yet downloaded so ticking 下载 after the fact still fetches the file.
function Get-History {
    $hist = @{}
    if (-not (Test-Path -LiteralPath $HistFile)) { return $hist }
    try { $raw = ([IO.File]::ReadAllText($HistFile) | ConvertFrom-Json) } catch { return $hist }
    if ($null -eq $raw) { return $hist }
    if ($raw -is [System.Array]) {
        foreach ($id in $raw) { if ($id) { $hist[[string]$id] = @{ print = $true; download = $false } } }
        return $hist
    }
    foreach ($p in $raw.PSObject.Properties) {
        $v = $p.Value
        $pr = $false; $dl = $false
        if ($v -is [bool]) { $pr = $v; $dl = $false }
        elseif ($v) {
            if ($null -ne $v.print) { $pr = [bool]$v.print }
            if ($null -ne $v.download) { $dl = [bool]$v.download }
        }
        $hist[$p.Name] = @{ print = $pr; download = $dl }
    }
    return $hist
}

function Save-History($hist) {
    $obj = @{}
    foreach ($k in $hist.Keys) { $obj[$k] = $hist[$k] }
    [IO.File]::WriteAllText($HistFile, (ConvertTo-Json -InputObject $obj -Depth 4), (New-Object System.Text.UTF8Encoding($false)))
}

function Test-Done($hist, $id, $what) {
    if (-not $hist.ContainsKey($id)) { return $false }
    $e = $hist[$id]
    if ($what -eq 'print') { return [bool]$e.print }
    return [bool]$e.download
}

function Mark-Done($hist, $id, $asPrint) {
    $e = @{ print = $false; download = $false }
    if ($hist.ContainsKey($id)) { $e.print = [bool]$hist[$id].print; $e.download = [bool]$hist[$id].download }
    $e.download = $true
    if ($asPrint) { $e.print = $true }
    $hist[$id] = $e
}

function Print-Document($filePath) {
    $pName = Get-ConfiguredPrinter
    if (-not $pName) { throw "no printer available" }
    $ext = [IO.Path]::GetExtension($filePath).ToLower()
    if ($ext -eq '.pdf') {
        $out = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'print-pdf.ps1') -Path $filePath -Printer $pName
    } elseif ($ImageExt -contains $ext) {
        $out = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'print-image.ps1') -Path $filePath -Printer $pName
    } else {
        $out = & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'print-office.ps1') -Path $filePath -Printer $pName
    }
    return ($out -join ' ')
}

$dwsExe = 'dws'
$bundledDws = Join-Path (Split-Path $PSScriptRoot) 'bin\dws.exe'
if (Test-Path -LiteralPath $bundledDws) { $dwsExe = $bundledDws }

# The CLI can occasionally hang on a single call; every invocation is bounded so one stuck
# conversation never freezes the whole poll loop.
function Invoke-Dws {
    param([string[]]$dwsArgs, [int]$timeoutMs = 60000)
    try {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $dwsExe
        $quoted = @()
        foreach ($a in $dwsArgs) {
            if ($null -eq $a) { continue }
            $s = [string]$a
            if ($s -match '[\s"]') { $s = '"' + ($s -replace '"', '\"') + '"' }
            $quoted += $s
        }
        $psi.Arguments = ($quoted -join ' ')
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.WorkingDirectory = $PSScriptRoot
        $p = [System.Diagnostics.Process]::Start($psi)
        $outTask = $p.StandardOutput.ReadToEndAsync()
        $errTask = $p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit($timeoutMs)) {
            try { $p.Kill() } catch { }
            Write-Log ("dws timeout after " + [int]($timeoutMs/1000) + "s: " + (($dwsArgs -join ' ') -replace '\s+', ' '))
            return $null
        }
        $out = $outTask.Result
        $err = $errTask.Result
        if ([string]::IsNullOrWhiteSpace($out)) { return $err }
        return $out
    } catch {
        Write-Log ("dws failed: " + $_.Exception.Message)
        return $null
    }
}

$history = Get-History
# Turning 下载 / 打印 on for a conversation should fetch what already arrived, not only what
# comes next, so a flag change schedules one catch-up pass over the last few days.
$prevFlags = @{}
$catchUp = @{}
$catchUpAt = @{}

while ($true) {
    $settings = Read-Settings
    $printExt = Get-PrintExt $settings
    $downloadExt = Get-DownloadExt $settings
    $dlDir = Get-DownloadDir $settings
    $pollSec = Get-PollSeconds $settings
    $script:Log = Get-LogPath $settings
    $popupLines = @()
    $jobs = @()

    # Capability switches from the UI: turning one off stops the matching work here.
    $caps = $null
    if ($settings -and $settings.capabilities) { $caps = $settings.capabilities }
    $capMessages = $true
    $capFiles = $true
    if ($caps) {
        if ($null -ne $caps.messages -and $caps.messages -eq $false) { $capMessages = $false }
        if ($null -ne $caps.files -and $caps.files -eq $false) { $capFiles = $false }
    }
    if (-not $capMessages) {
        Start-Sleep -Seconds $pollSec
        continue
    }

    if (-not $settings -or -not $settings.targets) {
        Write-Log "no targets configured, waiting"
        Start-Sleep -Seconds $pollSec
        continue
    }

    foreach ($t in @($settings.targets)) {
        if (-not $t.monitor) { continue }
        if (-not $t.id) { continue }
        $label = $t.name
        if ($t.corp) { $label = '[' + $t.corp + '] ' + $label }
        if ($t.kind -eq 'user') { $label = $label + '(单聊)' } else { $label = $label + '(群)' }
        # A change of the 下载 / 打印 switches means the user expects existing files too.
        $flagNow = ("{0}|{1}" -f [bool]$t.download, [bool]$t.print)
        if ($prevFlags.ContainsKey($t.id) -and $prevFlags[$t.id] -ne $flagNow) {
            # Only a switch that just turned on deserves a catch-up. The two writers (UI save and
            # the target sync) can flip a value back and forth, and treating every flip as
            # "user wants old files" reprinted the same files over and over.
            $was = [string]$prevFlags[$t.id]
            $wasDl = ($was.Split('|')[0] -eq 'True')
            $wasPr = ($was.Split('|')[1] -eq 'True')
            $turnedOn = (([bool]$t.download -and -not $wasDl) -or ([bool]$t.print -and -not $wasPr))
            $lastUp = [datetime]::MinValue
            if ($catchUpAt.ContainsKey($t.id)) { $lastUp = $catchUpAt[$t.id] }
            if ($turnedOn -and ((Get-Date) - $lastUp).TotalMinutes -ge 10) {
                $catchUp[$t.id] = (Get-Date).AddDays(-1)
                $catchUpAt[$t.id] = Get-Date
                Write-Log ("CATCHUP scheduled for " + $t.name + " -> " + $flagNow)
            }
        }
        $prevFlags[$t.id] = $flagNow
        try {
            $statePath = Get-StatePath $t.id
            $state = Get-State $statePath $t.id
            $fromDt = [datetime]::ParseExact($state.lastTime, 'yyyy-MM-dd HH:mm:ss', $null).AddMinutes(-2)
            $isCatchUp = $catchUp.ContainsKey($t.id)
            if ($isCatchUp -and $catchUp[$t.id] -lt $fromDt) { $fromDt = $catchUp[$t.id] }
            $from = $fromDt.ToString('yyyy-MM-dd HH:mm:ss')
            # Group and direct conversations both read fine by openConversationId;
            # --profile pins the read to the organization that conversation belongs to.
            $msgArgs = @()
            if ($t.profile) { $msgArgs += @('--profile', $t.profile) }
            $msgArgs += @('chat', 'message', 'list', '--group', $t.id, '--time', $from, '--direction', 'newer', '--limit', '100', '-f', 'json')
            $outText = Invoke-Dws $msgArgs 60000
            if (-not $outText) {
                Start-Sleep -Milliseconds 900
                $outText = Invoke-Dws $msgArgs 60000
            }
            if (-not $outText) { Write-Log ("ERROR: empty response for " + $t.name); continue }

            $joined = [string]$outText
            $si = $joined.IndexOf('{'); $ei = $joined.LastIndexOf('}')
            if ($si -lt 0 -or $ei -le $si) {
                Write-Log ("ERROR: no json for " + $t.name + " :: " + $joined.Substring(0, [Math]::Min(160, $joined.Length)).Replace("`n", " "))
                continue
            }
            $data = $joined.Substring($si, $ei - $si + 1) | ConvertFrom-Json
            $msgs = @()
            if ($data.result -and $data.result.messages) { $msgs = @($data.result.messages) }
            elseif ($data.messages) { $msgs = @($data.messages) }

            $seen = @($state.lastIds)
            $latest = $state.lastTime
            $newIds = @()
            foreach ($m in $msgs) {
                if (-not $m) { continue }
                $mid = $m.messageId; if (-not $mid) { $mid = $m.openMessageId }
                if (-not $mid) { continue }
                $sid = $m.senderId;  if (-not $sid) { $sid = $m.senderOpenDingTalkId }
                $txt = $m.text; if (-not $txt) { $txt = $m.content }
                if (-not ($seen -contains $mid)) {
                    $who = $m.sender; if ($sid -eq $MyId -or -not $who) { $who = '我' }
                    $tm = $m.createTime
                    $short = $tm; if ($tm -and $tm.Length -ge 16) { $short = $tm.Substring(11,5) }
                    $line = ("[{0}] {1} {2}: {3}" -f $label, $who, $short, $txt)
                    if ($t.popup) { $popupLines += $line }
                    $newIds += $mid
                } elseif (-not $isCatchUp) {
                    # Already handled and nothing was re-ticked: nothing to do for this message.
                    if ($m.createTime -gt $latest) { $latest = $m.createTime }
                    continue
                }

                if (($t.print -or $t.download) -and $capFiles -and $m.resources) {
                    foreach ($r in @($m.resources)) {
                        if (-not $r) { continue }
                        $isFile = ($r.resourceType -eq 'file') -or ($r.resourceIdType -eq 'fileId')
                        $isMedia = ($r.resourceType -eq 'image') -or ($r.resourceIdType -eq 'mediaId') -or ($r.resourceType -eq 'video')
                        if ($isFile) {
                            $fn = $null
                            if ($txt -match '\[文件\]\s+([^\r\n]+?)\s+fileId:') { $fn = $Matches[1].Trim() }
                            if (-not $fn) { continue }
                            $ext = [IO.Path]::GetExtension($fn).ToLower()
                            $wantPrint = ($t.print -and ($printExt -contains $ext))
                            $wantDownload = ($t.download -and ($downloadExt -contains $ext))
                            if (-not $wantPrint -and -not $wantDownload) { continue }
                            if ($wantDownload -and (Test-Done $history $mid 'download')) { continue }
                            if (-not $wantDownload -and (Test-Done $history $mid 'print')) { continue }
                            $jobs += [pscustomobject]@{ kind='file'; messageId=$mid; fileId=$r.resourceId; fileName=$fn; groupName=$t.name; profile=$t.profile; corp=$t.corp; doPrint=[bool]$wantPrint; doDownload=[bool]$wantDownload; conversation=$t.id }
                        } elseif ($isMedia) {
                            $ext = '.jpg'
                            if ($r.url -match '(\.[A-Za-z0-9]{2,4})(\?|$)') { $ext = $Matches[1].ToLower() }
                            if (-not ($ImageExt -contains $ext)) { $ext = '.jpg' }
                            $wantPrint = ($t.print -and ($printExt -contains $ext))
                            $wantDownload = ($t.download -and ($downloadExt -contains $ext))
                            if (-not $wantPrint -and -not $wantDownload) { continue }
                            if ($wantDownload -and (Test-Done $history $mid 'download')) { continue }
                            if (-not $wantDownload -and (Test-Done $history $mid 'print')) { continue }
                            $stamp = ([string]$m.createTime) -replace '[^0-9]', ''
                            if ($stamp.Length -ge 14) { $stamp = $stamp.Substring(8, 6) } else { $stamp = 'now' }
                            $shortId = $mid -replace '[^0-9A-Za-z]', ''
                            if ($shortId.Length -gt 6) { $shortId = $shortId.Substring(0, 6) }
                            $jobs += [pscustomobject]@{ kind='media'; messageId=$mid; fileId=$r.resourceId; fileName=('图片_' + $stamp + '_' + $shortId + $ext); groupName=$t.name; profile=$t.profile; corp=$t.corp; doPrint=[bool]$wantPrint; doDownload=[bool]$wantDownload; conversation=$t.id }
                        }
                    }
                }
                if ($m.createTime -gt $latest) { $latest = $m.createTime }
            }
            $trimmed = @($seen + $newIds)
            if ($trimmed.Count -gt 500) { $trimmed = $trimmed[($trimmed.Count - 500)..($trimmed.Count - 1)] }
            Save-State $statePath $latest $trimmed
            if ($isCatchUp) { $null = $catchUp.Remove($t.id) }
        } catch {
            Write-Log ("EXCEPTION [" + $t.name + "]: " + $_.Exception.Message)
        }
    }

    foreach ($job in $jobs) {
        $dest = $null
        try {
            $day = (Get-Date).ToString('yyyy-MM-dd')
            $dir = Get-ArchiveDir $dlDir $settings $job.groupName $day $job.corp
            $name = ($job.fileName -replace '[\\/:*?"<>|]', '_')
            $dest = Join-Path $dir $name
            $n = 1
            while (Test-Path -LiteralPath $dest) {
                $base = [IO.Path]::GetFileNameWithoutExtension($name)
                $ext = [IO.Path]::GetExtension($name)
                $dest = Join-Path $dir ($base + '(' + $n + ')' + $ext)
                $n++
            }
            $dlArgs = @()
            if ($job.profile) { $dlArgs += @('--profile', $job.profile) }
            if ($job.kind -eq 'media') {
                $dlArgs += @('chat', 'message', 'download-media', '--type', 'mediaId', '--resource-id', $job.fileId, '--message-id', $job.messageId, '--open-conversation-id', $job.conversation, '--output', $dest, '-f', 'json')
            } else {
                $dlArgs += @('drive', 'download', '--node', $job.fileId, '--output', $dest, '-f', 'json')
            }
            $null = Invoke-Dws $dlArgs 600000
            if (-not (Test-Path -LiteralPath $dest)) { throw "download failed" }
            Write-Log ("DOWNLOAD " + $job.fileName + " :: " + $dest)
            Mark-Done $history $job.messageId $false
            Save-History $history
        } catch {
            Write-Log ("DOWNLOAD-ERROR " + $job.fileName + " :: " + $_.Exception.Message)
            if ($job.doPrint) { $popupLines += ("-- 下载失败 " + $job.fileName) }
            continue
        }
        if ($job.doPrint -and (Test-Path -LiteralPath $dest)) {
            try {
                $res = Print-Document $dest
                $popupLines += ("-- 打印 " + $job.fileName + " -> " + $res)
                Write-Log ("PRINT " + $job.fileName + " :: " + $res)
                Mark-Done $history $job.messageId $true
                Save-History $history
            } catch {
                $popupLines += ("-- 打印失败 " + $job.fileName + ": " + $_.Exception.Message)
                Write-Log ("PRINT-ERROR " + $job.fileName + " :: " + $_.Exception.Message)
            }
        }
    }

    if ($popupLines.Count -gt 0) {
        $text = "钉钉有新消息：" + [Environment]::NewLine + [Environment]::NewLine + ($popupLines -join [Environment]::NewLine)
        try { $sh = New-Object -ComObject WScript.Shell; $sh.Popup($text, 25, "钉钉消息提醒", 64) | Out-Null } catch { }
        Write-Log ("NOTIFY " + ($popupLines -join ' | '))
    }
    Start-Sleep -Seconds $pollSec
}