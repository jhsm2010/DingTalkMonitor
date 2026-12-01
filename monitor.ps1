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
    if (-not $dir) { $dir = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Downloads' }
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    return $dir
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
    if ($safeOrg) { $parent = Join-Path $parent $safeOrg }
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
    try { Add-Content -LiteralPath $Log -Value ("[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg) -Encoding UTF8 } catch { }
}

function Get-PrintHistory {
    if (Test-Path -LiteralPath $HistFile) {
        try { return @(([IO.File]::ReadAllText($HistFile) | ConvertFrom-Json)) } catch { }
    }
    return @()
}
function Save-PrintHistory($ids) {
    [IO.File]::WriteAllText($HistFile, (ConvertTo-Json -InputObject @($ids) -Depth 3), (New-Object System.Text.UTF8Encoding($false)))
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

$printed = Get-PrintHistory

while ($true) {
    $settings = Read-Settings
    $printExt = Get-PrintExt $settings
    $downloadExt = Get-DownloadExt $settings
    $dlDir = Get-DownloadDir $settings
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
        Start-Sleep -Seconds 10
        continue
    }

    if (-not $settings -or -not $settings.targets) {
        Write-Log "no targets configured, waiting"
        Start-Sleep -Seconds 10
        continue
    }

    foreach ($t in @($settings.targets)) {
        if (-not $t.monitor) { continue }
        if (-not $t.id) { continue }
        $label = $t.name
        if ($t.corp) { $label = '[' + $t.corp + '] ' + $label }
        if ($t.kind -eq 'user') { $label = $label + '(单聊)' } else { $label = $label + '(群)' }
        try {
            $statePath = Get-StatePath $t.id
            $state = Get-State $statePath $t.id
            $from = ([datetime]::ParseExact($state.lastTime, 'yyyy-MM-dd HH:mm:ss', $null).AddMinutes(-2)).ToString('yyyy-MM-dd HH:mm:ss')
            # Group and direct conversations both read fine by openConversationId;
            # --profile pins the read to the organization that conversation belongs to.
            $profArgs = @()
            if ($t.profile) { $profArgs = @('--profile', $t.profile) }
            $raw = & dws @profArgs chat message list --group $t.id --time $from --direction newer --limit 50 -f json
            if (-not $raw) { Write-Log ("ERROR: empty response for " + $t.name); continue }

            $data = ($raw -join "`n") | ConvertFrom-Json
            $msgs = @()
            if ($data.result -and $data.result.messages) { $msgs = @($data.result.messages) }
            elseif ($data.messages) { $msgs = @($data.messages) }

            $seen = @($state.lastIds)
            $latest = $state.lastTime
            $newIds = @()
            foreach ($m in $msgs) {
                if (-not $m) { continue }
                $mid = $m.messageId; if (-not $mid) { $mid = $m.openMessageId }
                $sid = $m.senderId;  if (-not $sid) { $sid = $m.senderOpenDingTalkId }
                if (-not ($seen -contains $mid)) {
                    $txt = $m.text; if (-not $txt) { $txt = $m.content }
                    $who = $m.sender; if ($sid -eq $MyId -or -not $who) { $who = '我' }
                    $tm = $m.createTime
                    $short = $tm; if ($tm -and $tm.Length -ge 16) { $short = $tm.Substring(11,5) }
                    $line = ("[{0}] {1} {2}: {3}" -f $label, $who, $short, $txt)
                    if ($t.popup) { $popupLines += $line }
                    $newIds += $mid

                    if (($t.print -or $t.download) -and $capFiles -and $m.resources) {
                        foreach ($r in @($m.resources)) {
                            if (-not $r) { continue }
                            if ($r.resourceType -ne 'file' -and $r.resourceIdType -ne 'fileId') { continue }
                            $fn = $null
                            if ($txt -match '\[文件\]\s+([^\r\n]+?)\s+fileId:') { $fn = $Matches[1].Trim() }
                            if (-not $fn) { continue }
                            $ext = [IO.Path]::GetExtension($fn).ToLower()
                            $wantPrint = ($t.print -and ($printExt -contains $ext))
                            $wantDownload = ($t.download -and ($downloadExt -contains $ext))
                            if (-not ($wantPrint -or $wantDownload)) { continue }
                            if (@($printed) -contains $mid) { continue }
                            $jobs += [pscustomobject]@{ messageId=$mid; fileId=$r.resourceId; fileName=$fn; groupName=$t.name; profile=$t.profile; corp=$t.corp; doPrint=[bool]$wantPrint }
                        }
                    }
                }
                if ($m.createTime -gt $latest) { $latest = $m.createTime }
            }
            Save-State $statePath $latest @($seen + $newIds)
        } catch {
            Write-Log ("EXCEPTION [" + $t.name + "]: " + $_.Exception.Message)
        }
    }

    foreach ($job in $jobs) {
        $dest = $null
        try {
            $safe = ($job.messageId -replace '[^0-9A-Za-z]', '_')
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
            if ($job.profile) { $dlArgs = @('--profile', $job.profile) }
            $null = & dws @dlArgs drive download --node $job.fileId --output $dest -f json
            if (-not (Test-Path -LiteralPath $dest)) { throw "download failed" }
            Write-Log ("DOWNLOAD " + $job.fileName + " :: " + $dest)
            $printed = @($printed + $job.messageId)
            Save-PrintHistory $printed
        } catch {
            Write-Log ("DOWNLOAD-ERROR " + $job.fileName + " :: " + $_.Exception.Message)
            if ($job.doPrint) { $popupLines += ("-- 下载失败 " + $job.fileName) }
            continue
        }
        if ($job.doPrint) {
            try {
                $res = Print-Document $dest
                $popupLines += ("-- 打印 " + $job.fileName + " -> " + $res)
                Write-Log ("PRINT " + $job.fileName + " :: " + $res)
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
    Start-Sleep -Seconds 10
}