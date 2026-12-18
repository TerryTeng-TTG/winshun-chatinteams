# main.ps1 — terryteng.chatinteams：在 Win顺 里搜索、打开新版 Teams 的聊天（常驻插件，Windows PowerShell 5.1）。
# UI 自动化在 TeamsUia.cs。启动时优先加载预编译的 TeamsUia.dll（build.ps1 生成）；
# DLL 不存在或比源码旧时，现场用 Add-Type 编译源码（多花约 0.3–0.6 秒）。
# 查询只读 Teams 窗口，不改任何东西；只有用户按 Enter 时才去操作 Teams。

$script:StartedAt = (Get-Process -Id $PID).StartTime
Import-Module "$PSScriptRoot\WinShun.psm1"

$cs = Join-Path $PSScriptRoot 'TeamsUia.cs'
$dll = Join-Path $PSScriptRoot 'TeamsUia.dll'
if ((Test-Path -LiteralPath $dll) -and (Get-Item -LiteralPath $dll).LastWriteTimeUtc -ge (Get-Item -LiteralPath $cs).LastWriteTimeUtc) {
    # 按字节加载，不锁文件：插件运行时 build.ps1 也能覆盖 DLL。
    [void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))
    $helperFrom = 'TeamsUia.dll'
} else {
    Add-Type -ReferencedAssemblies UIAutomationClient, UIAutomationTypes, WindowsBase, System.Core `
        -TypeDefinition ([IO.File]::ReadAllText($cs, [Text.Encoding]::UTF8))
    $helperFrom = if (Test-Path -LiteralPath $dll) { 'TeamsUia.cs (TeamsUia.dll is older: run build.ps1)' } else { 'TeamsUia.cs' }
}
Write-WinShunDebug ('chatinteams: ready {0} ms after process start, helper from {1}' -f [int]((Get-Date) - $script:StartedAt).TotalMilliseconds, $helperFrom)
# 拼音来自 Windows 自带的 ICU（icu.dll）。旧版 Windows 没有它时，拼音匹配不可用，其余照常。
if (-not [ChatInTeams.Pinyin]::Available) { Write-WinShunDebug 'chatinteams: no pinyin (icu.dll Han-Latin not available on this Windows)' }
$script:FirstQueryLogged = $false

$script:Rows = @()                       # 侧栏里刚读到的聊天（Fresh），后面接着以前见过的（Fresh = $false）
$script:Known = $null                    # 记得的聊天（chats.json）：没有消息，只有 id、类型、名称、最后见到的日期
$script:Live = $false                    # 最近一次是不是从 Teams 窗口读到了聊天
$script:MaxKnown = 300                   # 最多记这么多个聊天
$script:ForgetDays = 90                  # 这么多天没在侧栏里见到就忘掉
$script:ReadAt = [datetime]::MinValue
$script:WindowState = 'NotRunning'      # NotInstalled / NotRunning / Hidden / Minimized / Normal
$script:Install = $null                  # Teams.GetInstall()：没在运行时每 30 秒查一次装没装
$script:InstallAt = [datetime]::MinValue
$script:Probe = $null                    # 窗口读得到却没读出聊天时，Teams.Probe() 的结果（判断是没在聊天页面还是界面变了）
$script:ProbeAt = [datetime]::MinValue
$script:ProbeLogged = ''
$script:DownloadUrl = 'https://www.microsoft.com/microsoft-teams/download-app'
$script:SavedKey = $null
$script:FreshMs = 2000                   # 这么久之内的读数直接复用：打字时不必每个键都去读窗口
$script:TeamsIcon = 'app:MSTeams_8wekyb3d8bbwe!MSTeams'

function Get-Text([string] $Zh, [string] $En) { if ((Get-WinShunLocale) -eq 'zh') { $Zh } else { $En } }

# ---- 记得的聊天：只存 id、类型、名称和日期（不存消息）----------------------------------------------
# 侧栏只渲染最近的几十个聊天；记下见过的，滚出侧栏的聊天也能搜到，再用 chat id 的深链接打开。
# Teams 关在托盘里时，列出的也是这些（“上次看到的”）。

function Get-CachePath($plugin) {
    $dir = [string]$plugin.dataDir
    if (-not $dir) { $dir = [string]$env:WS_DATA_DIR }
    if (-not $dir) { return $null }
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    Join-Path $dir 'chats.json'
}

function Get-RowKey($r) { if ($r.ChatId) { [string]$r.ChatId } else { "$($r.Kind)|$($r.Title)" } }

function New-KnownRow([string] $Id, [string] $Kind, [string] $KindLabel, [string] $Title, [string] $Seen, [int] $Order) {
    [pscustomobject]@{ ChatId = $Id; Kind = $Kind; KindLabel = $KindLabel; Title = $Title; Seen = $Seen; Fresh = $false
        Presence = ''; Preview = ''; Time = ''; Unread = $false; RawName = ''; Order = $Order }
}

function Read-ChatCache($plugin) {
    $path = Get-CachePath $plugin
    if (-not $path -or -not (Test-Path -LiteralPath $path)) { return @() }
    try {
        $list = [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8) | ConvertFrom-Json
        $order = 0
        foreach ($c in @($list)) {
            if (-not $c.title) { continue }
            New-KnownRow ([string]$c.id) ([string]$c.kind) ([string]$c.kindLabel) ([string]$c.title) ([string]$c.seen) $order
            $order++
        }
    } catch {
        Write-WinShunDebug "chatinteams: cannot read cache: $($_.Exception.Message)"
    }
}

function Save-ChatCache($plugin, $known) {
    $path = Get-CachePath $plugin
    if (-not $path) { return }
    $list = @($known | ForEach-Object { [ordered]@{ id = $_.ChatId; kind = $_.Kind; kindLabel = $_.KindLabel; title = $_.Title; seen = $_.Seen } })
    try {
        [IO.File]::WriteAllText($path, (ConvertTo-Json -InputObject $list -Depth 3 -Compress), (New-Object Text.UTF8Encoding $false))
    } catch {
        Write-WinShunDebug "chatinteams: cannot write cache: $($_.Exception.Message)"
    }
}

# 侧栏里的（按侧栏顺序）在前，以前见过、这次不在侧栏里的在后。
function Merge-Chats($live, $known) {
    $today = (Get-Date).ToString('yyyy-MM-dd')
    $cutoff = (Get-Date).AddDays(-$script:ForgetDays).ToString('yyyy-MM-dd')
    $keys = @{}
    $out = New-Object System.Collections.Generic.List[object]
    foreach ($r in $live) {
        $k = Get-RowKey $r
        if ($keys.ContainsKey($k)) { continue }
        $keys[$k] = $true
        $out.Add($r)
    }
    foreach ($r in $known) {
        if ($out.Count -ge $script:MaxKnown) { break }
        # 没有 id 的（0.3.0 的缓存）打不开深链接，侧栏读到了就不再要。
        if (-not $r.ChatId) { continue }
        if ($r.Seen -and $r.Seen -lt $cutoff) { continue }
        if ($keys.ContainsKey($r.ChatId)) { continue }
        $keys[$r.ChatId] = $true
        $r.Order = $out.Count
        $out.Add($r)
    }
    $rows = $out.ToArray()
    # 下次合并和 Teams 关进托盘时用的“记得的”：都是 Fresh = $false 的副本。
    $script:Known = @(foreach ($r in $rows) {
        $seen = if ($r.Fresh) { $today } else { [string]$r.Seen }
        New-KnownRow ([string]$r.ChatId) ([string]$r.Kind) ([string]$r.KindLabel) ([string]$r.Title) $seen ([int]$r.Order)
    })
    $rows
}

# ---- 读 Teams 窗口 ----------------------------------------------------------------------------

# 读 Teams 的几处调用：查询只经过这几个函数（测试时可以换成假的）。
function Find-TeamsWindow { [ChatInTeams.Teams]::FindWindow() }
function Get-TeamsInstall { [ChatInTeams.Teams]::GetInstall() }
function Read-TeamsChats($Handle) { [ChatInTeams.Teams]::ReadChats($Handle) }
function Get-TeamsProbe($Handle) { [ChatInTeams.Teams]::Probe($Handle) }
function Get-TeamsRunningVersion { [ChatInTeams.Teams]::RunningVersion() }

function Get-KindLabel([string] $Kind) {
    switch ($Kind) {
        'group' { Get-Text '群组聊天' 'Group chat' }
        'meeting' { Get-Text '会议聊天' 'Meeting chat' }
        default { Get-Text '聊天' 'Chat' }
    }
}

function Get-TeamsVersion {
    $v = Get-TeamsRunningVersion
    if (-not $v -and $script:Install) { $v = $script:Install.Version }
    if ($v) { $v } else { '?' }
}

# 窗口读得到、却一个聊天也没读出来：看看是 Teams 没停在聊天页面，还是界面变了。最多 30 秒看一次，有变化才记日志。
function Update-Probe($w) {
    if (((Get-Date) - $script:ProbeAt).TotalSeconds -lt 30) { return }
    $script:ProbeAt = Get-Date
    $script:Probe = Get-TeamsProbe $w.Handle
    $line = "chatinteams: no chats read (Teams $(Get-TeamsVersion), $($w.State)): $($script:Probe)"
    if ($line -ne $script:ProbeLogged) { Write-WinShunDebug $line; $script:ProbeLogged = $line }
}

function Update-Chats($plugin) {
    if (((Get-Date) - $script:ReadAt).TotalMilliseconds -lt $script:FreshMs) { return }
    if ($null -eq $script:Known) { $script:Known = @(Read-ChatCache $plugin) }
    $w = Find-TeamsWindow
    $state = [string]$w.State
    if ($w.State -eq [ChatInTeams.TeamsState]::NotRunning) {
        if ($null -eq $script:Install -or ((Get-Date) - $script:InstallAt).TotalSeconds -gt 30) {
            $script:Install = Get-TeamsInstall
            $script:InstallAt = Get-Date
        }
        if (-not $script:Install.Installed) { $state = 'NotInstalled' }
    }
    $script:WindowState = $state
    $readable = $w.State -eq [ChatInTeams.TeamsState]::Normal -or $w.State -eq [ChatInTeams.TeamsState]::Minimized
    $rows = @()
    if ($readable) { $rows = @(Read-TeamsChats $w.Handle) }
    $script:ReadAt = Get-Date
    if ($rows.Count -gt 0) {
        # 显示语言不是中英文时，Teams 的行名称拆不出类型的字样，类型按 chat id 判断：标签用自己的。
        foreach ($r in $rows) { if (-not $r.KindLabel) { $r.KindLabel = Get-KindLabel $r.Kind } }
        $script:Probe = $null
        $script:Live = $true
        $script:Rows = @(Merge-Chats $rows $script:Known)
        # 只在名单（id、名称、顺序、日期）变了时写文件。
        $key = ($script:Known | ForEach-Object { "$($_.ChatId)|$($_.Kind)|$($_.Title)|$($_.Seen)" }) -join "`n"
        if ($key -ne $script:SavedKey) {
            Save-ChatCache $plugin $script:Known
            $script:SavedKey = $key
        }
    } else {
        # 窗口在托盘里，或者 Teams 停在“日历”“活动”这类没有聊天列表的页面：用记得的。
        # 没装 Teams 时不列：那些聊天打不开（chats.json 留着，装回来还能用）。
        $script:Live = $false
        $script:Rows = if ($state -eq 'NotInstalled') { @() } else { @($script:Known) }
        if ($readable) { Update-Probe $w } else { $script:Probe = $null }
    }
}

# 每个词：名称里有这段文字；或者（两个以上字母/数字的词）按拼音或首字母对得上名称：
# zmjc、zhoumo、zhoumjc、jucan 都能找到“周末聚餐群”，js 找到 John Smith（见 TeamsUia.cs 里的 Pinyin）；
# 或者（设置开着时）最后一条消息里有。
function Find-Chats($Rows, [string] $Text, [bool] $MatchPreview, [bool] $Meetings) {
    $words = @($Text -split '\s+' | Where-Object { $_ })
    $ic = [StringComparison]::OrdinalIgnoreCase
    foreach ($r in $Rows) {
        if (-not $Meetings -and $r.Kind -eq 'meeting') { continue }
        if ($words.Count -eq 0) { [pscustomobject]@{ Row = $r; Score = 0 }; continue }
        $title = [string]$r.Title
        $inTitle = $true
        $byPinyin = $false
        $pinyinAtStart = $false
        $ok = $true
        foreach ($wd in $words) {
            if ($title.IndexOf($wd, $ic) -ge 0) { continue }
            if ($wd.Length -ge 2 -and $wd -match '^[A-Za-z0-9]+$') {
                $at = [ChatInTeams.Pinyin]::Match($title, $wd)
                if ($at -ge 0) {
                    $byPinyin = $true
                    if ($at -eq 0 -and $wd -eq $words[0]) { $pinyinAtStart = $true }
                    continue
                }
            }
            $inTitle = $false
            if ($MatchPreview -and $r.Preview -and ([string]$r.Preview).IndexOf($wd, $ic) -ge 0) { continue }
            $ok = $false
            break
        }
        if (-not $ok) { continue }
        # 名称开头就对上 4；名称里对上 3；拼音从名称开头对上 3、从中间对上 2；靠最后一条消息才对上 1。
        $score = if (-not $inTitle) { 1 }
                 elseif ($title.StartsWith($words[0], $ic)) { 4 }
                 elseif ($byPinyin) { if ($pinyinAtStart) { 3 } else { 2 } }
                 else { 3 }
        [pscustomobject]@{ Row = $r; Score = $score }
    }
}

# ---- 快速回复：tm 聊天名 > 内容 ------------------------------------------------------------------

$script:ReplyMarks = '>》＞'   # 中文输入法下 Shift+. 打出来的是 》

function Resolve-Reply([string] $Text, $Rows) {
    if ($Text.IndexOfAny($script:ReplyMarks.ToCharArray()) -lt 0) { return $null }
    $ic = [StringComparison]::OrdinalIgnoreCase
    # 先按完整的聊天名配（Tab 补全出来的就是完整名字，名字里有 > 也不会切错）。同名时侧栏里的、靠上的优先。
    foreach ($r in @($Rows | Sort-Object @{ Expression = { ([string]$_.Title).Length }; Descending = $true }, @{ Expression = { [int]$_.Order }; Ascending = $true })) {
        $t = [string]$r.Title
        if ($Text.Length -gt $t.Length -and $Text.StartsWith($t, $ic)) {
            $rest = $Text.Substring($t.Length).TrimStart()
            if ($rest.Length -gt 0 -and $script:ReplyMarks.IndexOf($rest[0]) -ge 0) {
                return [pscustomobject]@{ Who = $t; Message = $rest.Substring(1).Trim(); Exact = $r }
            }
        }
    }
    $i = $Text.IndexOfAny($script:ReplyMarks.ToCharArray())
    [pscustomobject]@{ Who = $Text.Substring(0, $i).Trim(); Message = $Text.Substring($i + 1).Trim(); Exact = $null }
}

function Get-ItemKey($r) { if ($r.ChatId) { [string]$r.ChatId } else { "$($r.Kind):$($r.Title)" } }

function New-ReplyItem($r, [string] $Message, [int] $Score) {
    $msg = [ChatInTeams.Teams]::CleanReply($Message)
    $title = (Get-Text '回复「{0}」' 'Reply to "{0}"') -f $r.Title
    $id = "reply:$(Get-ItemKey $r)"
    $icon = 'ph:arrow-bend-up-left'
    $last = if ($r.Fresh -and $r.Preview) { ((Get-Text '最后一条：{0}' 'Last: {0}') -f $r.Preview) + $(if ($r.Time) { " · $($r.Time)" } else { '' }) } else { '' }
    if (-not $msg) {
        $sub = Get-Text '在 > 后面输入要回复的内容' 'Type your reply after >'
        if ($last) { $sub = "$sub · $last" }
        return New-WinShunItem -Id $id -Title $title -Subtitle $sub -Icon $icon -Score $Score -Invalid
    }
    $sub = if ($last) { $last } else { Get-Text 'Enter 填入 Teams 的输入框，由你按发送' 'Enter puts it into Teams; you press Send' }
    $lines = @(
        ((Get-Text '填入「{0}」的输入框，不会自动发送：在 Teams 里检查后按 Enter 发送。' 'Goes into the compose box of "{0}" without sending: check it in Teams and press Enter.') -f $r.Title),
        '',
        $msg)
    if ($last) { $lines += @('', $last) }
    New-WinShunItem -Id $id -Title $title -Subtitle $sub -Icon $icon -Score $Score -Preview ($lines -join "`n") `
        -Data @{ id = [string]$r.ChatId; kind = [string]$r.Kind; title = [string]$r.Title; raw = [string]$r.RawName; message = $msg } `
        -Actions @((New-WinShunAction -Id 'reply' -Title (Get-Text '填入 Teams 输入框' 'Put into Teams') -Key 'Enter'))
}

function Get-ReplyItems([string] $Text, $Reply, [bool] $Meetings) {
    $targets = @()
    if ($Reply.Exact) {
        $targets = @($Reply.Exact)
    } elseif ($Reply.Who) {
        $targets = @(Find-Chats $script:Rows $Reply.Who $false $Meetings |
            Sort-Object @{ Expression = 'Score'; Descending = $true }, @{ Expression = { $_.Row.Order }; Ascending = $true } |
            Select-Object -First 5 | ForEach-Object { $_.Row })
    }
    if ($targets.Count -eq 0) {
        $hint = if ($Reply.Who) { (Get-Text '没找到「{0}」：先在 Teams 里打开一次这个聊天' 'No chat "{0}" seen yet: open it in Teams once') -f $Reply.Who }
                else { Get-Text '在 > 前面写聊天的名字，或者先选中聊天再按 Tab' 'Put the chat name before >, or pick a chat and press Tab' }
        return @(New-WinShunItem -Id 'hint:reply' -Title (Get-Text '回复谁？' 'Reply to whom?') -Subtitle $hint -Icon 'ph:info' -Score 1 -Invalid)
    }
    $i = 0
    foreach ($r in $targets) {
        New-ReplyItem $r $Reply.Message ([Math]::Max(5, 95 - $i))
        $i++
    }
}

function Get-ReplyFailure([string] $Result) {
    switch ($Result) {
        'notfound' { Get-Text '侧栏里没找到这个聊天' 'The chat is not in the sidebar' }
        'notconfirmed' { Get-Text '没能确认打开的是这个聊天' 'Could not confirm the right chat was open' }
        'nocompose' { Get-Text '没找到 Teams 的输入框' 'Teams compose box not found' }
        'nofocus' { Get-Text 'Teams 没能拿到键盘焦点' 'Teams did not get the keyboard focus' }
        'keysdown' { Get-Text '按键一直没有松开' 'Keys were still held down' }
        default { Get-Text '没有填入' 'Nothing was typed' }
    }
}

# ---- 结果行 -----------------------------------------------------------------------------------

function New-InstallItem {
    $sub = if ($script:Install -and $script:Install.Classic) {
        Get-Text '只找到经典版 Teams，这个插件只支持新版 Teams · Enter 打开下载页面' 'Only the classic Teams is installed; this plugin needs the new Teams · Enter opens the download page'
    } else {
        Get-Text '这个插件要配合新版 Teams 使用（公司电脑一般由 IT 安装）· Enter 打开下载页面' 'This plugin works with the new Teams (IT usually installs it on work PCs) · Enter opens the download page'
    }
    New-WinShunItem -Id 'teams:install' -Title (Get-Text '没有找到新版 Microsoft Teams' 'The new Microsoft Teams is not installed') `
        -Subtitle $sub -Icon 'ph:warning-circle' -Score 100 `
        -Actions @((New-WinShunAction -Id 'open' -Title (Get-Text '打开下载页面' 'Open the download page') -Key 'Enter'))
}

# 窗口读得到但没读出聊天时，列表底部的说明（按 Probe 的结果分两种）。
function New-NoChatsHint {
    $p = $script:Probe
    if ($p -and $p.TreeItems -gt 0 -and $p.Chats -eq 0) {
        $title = Get-Text '认不出 Teams 侧栏里的聊天' 'Cannot read the chats in the Teams sidebar'
        $sub = Get-Text 'Teams 更新后界面可能变了：可以先用“在 Teams 中搜索”；plugins.log 里有详细记录' 'Teams may have changed after an update: use "Search Teams" for now; plugins.log has details'
    } else {
        $title = Get-Text '没读到 Teams 的聊天列表' 'No chat list in the Teams window'
        $sub = Get-Text '在 Teams 里点左侧的“聊天”，或者等 Teams 加载完' 'Click Chat on the left in Teams, or wait until Teams has loaded'
    }
    New-WinShunItem -Id 'hint:nochats' -Invalid -Score 1 -Icon 'ph:info' -Title $title -Subtitle $sub
}

function New-OpenTeamsItem {
    $title = Get-Text '打开 Teams' 'Open Teams'
    switch ($script:WindowState) {
        'NotRunning' { $title = Get-Text '启动 Teams' 'Start Teams'; $sub = Get-Text 'Teams 没在运行' 'Teams is not running' }
        'Hidden' { $sub = Get-Text 'Teams 在系统托盘里' 'Teams is in the notification area' }
        'Minimized' { $sub = Get-Text 'Teams 已最小化' 'Teams is minimized' }
        default { $sub = 'Microsoft Teams' }
    }
    New-WinShunItem -Id 'teams:open' -Title $title -Subtitle $sub -Icon $script:TeamsIcon -Score 100 -Favorite `
        -Actions @((New-WinShunAction -Id 'open' -Title (Get-Text '打开' 'Open') -Key 'Enter'))
}

function New-SearchItem([string] $Text) {
    New-WinShunItem -Id 'teams:search' -Title ((Get-Text '在 Teams 中搜索“{0}”' 'Search Teams for "{0}"') -f $Text) `
        -Subtitle (Get-Text '找侧栏里没有的聊天、联系人和群组' 'Find chats, people and groups not in the sidebar') `
        -Icon 'ph:magnifying-glass' -Score 3 -Data @{ text = $Text } `
        -Actions @((New-WinShunAction -Id 'search' -Title (Get-Text '搜索' 'Search') -Key 'Enter'))
}

function New-ChatItem($r, [int] $Score, [string] $Keyword) {
    $icon = switch ($r.Kind) { 'group' { 'ph:users-three' } 'meeting' { 'ph:video-camera' } default { 'ph:user' } }
    $live = [bool]$r.Fresh
    $parts = @()
    if ($r.Unread) { $parts += (Get-Text '● 未读' '● Unread') }
    if ($live) {
        if ($r.Preview) { $parts += $r.Preview }
        if ($r.Time) { $parts += $r.Time }
        if (-not $r.Preview -and -not $r.Time) { $parts += $r.KindLabel }
    } else {
        $parts += ((Get-Text '上次看到的 · {0}' 'Last seen · {0}') -f $r.KindLabel)
    }
    $lines = @([string]$r.Title)
    $kindLine = [string]$r.KindLabel
    if ($r.Presence) { $kindLine += " · $($r.Presence)" }
    $lines += $kindLine
    if ($live -and $r.Preview) { $lines += ((Get-Text '最后一条消息（{1}）：{0}' 'Last message ({1}): {0}') -f $r.Preview, $r.Time) }
    # Tab（autocomplete）和 Shift+Enter 都把输入框换成“tm 聊天名 > ”，接着打回复内容。
    $replyQuery = "$Keyword $($r.Title) > "
    $preview = if ($live) { [string]$r.Preview } else { '' }
    New-WinShunItem -Id "chat:$(Get-ItemKey $r)" -Title $r.Title -Subtitle ($parts -join ' · ') -Icon $icon -Score $Score `
        -Copy $preview -Preview ($lines -join "`n") -Favorite -Autocomplete $replyQuery `
        -Data @{ id = [string]$r.ChatId; kind = [string]$r.Kind; title = [string]$r.Title; raw = [string]$r.RawName; preview = $preview; reply = $replyQuery }
}

# ---- 协议 -------------------------------------------------------------------------------------

$onQuery = {
    param($q, $plugin)
    $queryStart = Get-Date
    Update-Chats $plugin
    if (-not $script:FirstQueryLogged) {
        $script:FirstQueryLogged = $true
        Write-WinShunDebug ('chatinteams: first read {0} ms, {1} rows ({2}), {3} ms after process start, Teams {4}' -f [int]((Get-Date) - $queryStart).TotalMilliseconds,
            $script:Rows.Count, $(if ($script:Live) { "live, Teams $($script:WindowState)" } else { "cached, Teams $($script:WindowState)" }),
            [int]((Get-Date) - $script:StartedAt).TotalMilliseconds, (Get-TeamsVersion))
    }
    if ($script:WindowState -eq 'NotInstalled') {
        $only = @(New-InstallItem)
        return @{ items = $only; rerun = 10 }
    }
    $s = $plugin.settings
    $maxRows = 50
    if ($s -and $s.maxRows) { $maxRows = [Math]::Max(1, [Math]::Min(200, [int]$s.maxRows)) }
    $matchPreview = -not ($s -and $s.matchPreview -eq $false)
    $meetings = -not ($s -and $s.meetingChats -eq $false)
    $text = ([string]$q.text).Trim()
    $keyword = if ($q.keyword) { [string]$q.keyword } else { 'tm' }

    $reply = Resolve-Reply $text $script:Rows
    if ($reply) {
        $replyItems = @(Get-ReplyItems $text $reply $meetings)
        return @{ items = $replyItems }
    }

    $items = New-Object System.Collections.Generic.List[object]
    if (-not $text) { $items.Add((New-OpenTeamsItem)) }
    # 什么都没输时只列侧栏里的（和 Teams 一致）；输了字才把以前见过的也搜进来。
    $pool = if (-not $text -and $script:Live) { @($script:Rows | Where-Object { $_.Fresh }) } else { $script:Rows }
    $hits = @(Find-Chats $pool $text $matchPreview $meetings |
        Sort-Object @{ Expression = 'Score'; Descending = $true }, @{ Expression = { $_.Row.Order }; Ascending = $true } |
        Select-Object -First $maxRows)
    $i = 0
    foreach ($h in $hits) {
        $items.Add((New-ChatItem $h.Row ([Math]::Max(5, 95 - $i)) $keyword))
        $i++
    }
    if ($text) {
        $items.Add((New-SearchItem $text))
    } elseif ($null -ne $script:Probe) {
        # 窗口读得到，却没读出聊天（列出的是记得的那些）。
        $items.Add((New-NoChatsHint))
    } elseif ($hits.Count -eq 0 -and $script:WindowState -ne 'NotRunning') {
        $items.Add((New-WinShunItem -Id 'hint:empty' -Invalid -Score 1 -Icon 'ph:info' `
            -Title (Get-Text '还没读到聊天' 'No chats read yet') `
            -Subtitle (Get-Text '在 Teams 里打开一次“聊天”页面，这里就会列出侧栏里的聊天' 'Open Chat in Teams once; its sidebar chats then show here')))
    }
    # 列表开着时每 5 秒再读一次，未读和最后一条消息跟着变。
    # .ToArray()：Windows PowerShell 5.1 在哈希表字面量里对泛型 List 用 @() 会报“Argument types do not match”。
    @{ items = $items.ToArray(); rerun = 5 }
}

$onAction = {
    param($a, $plugin)
    $id = [string]$a.item.id
    $data = $a.item.data
    $script:ReadAt = [datetime]::MinValue

    # 注意：LaunchTeams / OpenByLink 返回 bool，单独写一行会混进返回的效果列表，要么用在 if 里，要么 [void]。
    $notInstalled = @((New-WinShunEffect -Notify (Get-Text '没有找到新版 Microsoft Teams' 'The new Microsoft Teams is not installed')), (New-WinShunEffect -Keep))

    if ($id -eq 'teams:install') {
        return @((New-WinShunEffect -OpenUrl $script:DownloadUrl), (New-WinShunEffect -Hide))
    }

    if ($id -eq 'teams:open') {
        if ($null -eq [ChatInTeams.Teams]::Show() -and -not [ChatInTeams.Teams]::LaunchTeams()) { return $notInstalled }
        return @((New-WinShunEffect -Hide))
    }

    if ($id -eq 'teams:search') {
        $r = [ChatInTeams.Teams]::Search([string]$data.text)
        if ($r -eq 'noteams') {
            if (-not [ChatInTeams.Teams]::LaunchTeams()) { return $notInstalled }
            return @((New-WinShunEffect -Notify (Get-Text 'Teams 正在启动，启动后再搜一次' 'Teams is starting; search again when it is up')), (New-WinShunEffect -Keep))
        }
        if ($r -eq 'nosearch') {
            return @((New-WinShunEffect -Notify (Get-Text '没找到 Teams 的搜索框' 'Teams search box not found')), (New-WinShunEffect -Keep))
        }
        return @((New-WinShunEffect -Hide))
    }

    if ($id.StartsWith('reply:')) {
        $msg = [string]$data.message
        $r = [ChatInTeams.Teams]::FillCompose([string]$data.kind, [string]$data.title, [string]$data.raw, [string]$data.id, $msg)
        Write-WinShunDebug "chatinteams: reply -> $r$(if (-not $data.id) { ' (no chat id)' })"
        if ($r -eq 'ok' -or $r -eq 'appended' -or $r -eq 'unverified') {
            # 已填进输入框：Teams 在前台、光标在输入框里，用户检查后自己按 Enter 发送。
            return @((New-WinShunEffect -Hide))
        }
        if ($r -eq 'empty') {
            return @((New-WinShunEffect -Notify (Get-Text '回复是空的' 'The reply is empty')), (New-WinShunEffect -Keep))
        }
        # 没填进去：把内容放进剪贴板，通知里不写聊天名和内容（通知会留在操作中心）。
        $why = Get-ReplyFailure $r
        if ($r -eq 'noteams') {
            # 有 chat id 就用深链接启动：Teams 起来后直接停在这个聊天上。
            if ([ChatInTeams.Teams]::OpenByLink([string]$data.id)) {
                $why = Get-Text 'Teams 没在运行，正在启动并打开这个聊天' 'Teams was not running; it is starting with this chat'
            } elseif ([ChatInTeams.Teams]::LaunchTeams()) {
                $why = Get-Text 'Teams 没在运行，正在启动' 'Teams was not running and is starting'
            } else {
                $why = Get-Text '没有找到新版 Microsoft Teams' 'The new Microsoft Teams is not installed'
            }
        } elseif ($r -eq 'notfound') {
            [void][ChatInTeams.Teams]::Search([string]$data.title)
        }
        Send-WinShunToast -Title (Get-Text '回复没有填进 Teams' 'Reply not put into Teams') `
            -Text ((Get-Text '{0}。内容已复制到剪贴板，可以在 Teams 里按 Ctrl+V 粘贴。' '{0}. It is on the clipboard: paste it in Teams with Ctrl+V.') -f $why)
        return @((New-WinShunEffect -Copy $msg), (New-WinShunEffect -Hide))
    }

    if ($id.StartsWith('chat:')) {
        switch ($a.action) {
            'copy' {
                if ($data.preview) {
                    return @((New-WinShunEffect -Copy ([string]$data.preview)), (New-WinShunEffect -Notify (Get-Text '已复制' 'Copied')), (New-WinShunEffect -Hide))
                }
                return @((New-WinShunEffect -Notify (Get-Text '这一行没有消息可复制' 'No message on this row')), (New-WinShunEffect -Keep))
            }
            'reply' {
                $q = if ($data.reply) { [string]$data.reply } else { "tm $($data.title) > " }
                return @((New-WinShunEffect -SetQuery $q))
            }
            default {
                $r = [ChatInTeams.Teams]::OpenChat([string]$data.kind, [string]$data.title, [string]$data.raw, [string]$data.id)
                Write-WinShunDebug "chatinteams: open chat -> $r$(if (-not $data.id) { ' (no chat id)' })"
                if ($r -eq 'noteams') {
                    if ([ChatInTeams.Teams]::OpenByLink([string]$data.id)) {
                        # 深链接会启动 Teams 并打开这个聊天。
                        return @((New-WinShunEffect -Hide))
                    }
                    if (-not [ChatInTeams.Teams]::LaunchTeams()) { return $notInstalled }
                    return @((New-WinShunEffect -Notify (Get-Text 'Teams 正在启动，启动后再按一次 Enter' 'Teams is starting; press Enter again when it is up')), (New-WinShunEffect -Keep))
                }
                if ($r -eq 'notfound') {
                    # 侧栏里已经没有这一行（滚出去了或改了名）：交给 Teams 自己的搜索。
                    [void][ChatInTeams.Teams]::Search([string]$data.title)
                }
                return @((New-WinShunEffect -Hide))
            }
        }
    }
    @((New-WinShunEffect -Hide))
}

# 被点源（. .\main.ps1）时不进协议循环：测试脚本可以直接调用上面的函数。
if ($MyInvocation.InvocationName -ne '.') {
    Start-WinShunPlugin -Name 'chatinteams' -OnQuery $onQuery -OnAction $onAction
}
