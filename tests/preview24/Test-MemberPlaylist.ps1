param(
    [Parameter(Mandatory)][string]$SessionFile,
    [ValidateSet('Prepare','Join','Copy','CaptureCopied','Switch','Finish','Account','Cleanup')][string]$Stage,
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..')
)

. (Join-Path $PSScriptRoot 'AcceptanceUi.ps1') -SessionFile $SessionFile -BaselineRoot $BaselineRoot
$clip = Join-Path $BaselineRoot 'evidence/preview19-player-controls/fixtures/Episode01.mp4'
$otherClip = Join-Path $BaselineRoot 'evidence/preview19-player-controls/fixtures/Episode02.mp4'
$names = @{host='甲 · 房主';guest='乙 · 跟随';existing='丙 · 跟随'}
$listItems = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)
$windowItems = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::Window)

function Check([bool]$Passed,[string]$Message) { if (!$Passed) { throw $Message } }
function Text([string]$Role,[string]$Id) { (Widget $Role $Id).Current.Name }
function Panel([string]$Role,[string]$Entry,[string]$Content) {
    if (!(Present $Role $Content)) {
        if (!(Present $Role $Entry)) {
            Activate $Role
            MovePointer $Role
        }
        ClickWidget $Role $Entry
    }
    $null = Until { Present $Role $Content } "$Role $Content"
}
function CloseSidebar([string]$Role) {
    if (Present $Role CloseSidebar) {
        ClickWidget $Role CloseSidebar
        $null = Until { !(Present $Role CloseSidebar) } "$Role sidebar closed"
    }
}
function Slot([string]$Role,[int]$Number) {
    Panel $Role ShowEpisodes EpisodeList
    $row = Until { (Present $Role EpisodeList).FindAll($desc,$listItems) |
        Where-Object { $_.Current.Name -like "第 $Number 集*" } | Select-Object -First 1 } "$Role row $Number"
    $row.GetCurrentPattern($selection).Select()
}
function SwitchSlot([string]$Role,[int]$Number) {
    Slot $Role $Number
    ClickWidget $Role SwitchEpisode
    FollowSlot $Role $Number
    CloseSidebar $Role
}
function FollowSlot([string]$Role,[int]$Number) {
    $null = Until { (Widget $Role EpisodeName).Current.HelpText -eq "第 $Number 集" } "$Role at slot $Number" 14
}
function EpisodeRows([string]$Role) {
    Panel $Role ShowEpisodes EpisodeList
    (Present $Role EpisodeList).FindAll($desc,$listItems) | ForEach-Object { $_.Current.Name.Trim() }
}
function AddGaps([string]$Role,[int]$Count) {
    Panel $Role ShowEpisodes EpisodeList
    1..$Count | ForEach-Object { ClickWidget $Role AddEpisodeGap }
    $null = Until { @(EpisodeRows $Role).Count -ge $Count } "$Role $Count slots"
    CloseSidebar $Role
}
function DialogWith([string]$Role,[string]$Id) {
    foreach ($root in (@(SameProcessWindows $Role) + @((WindowFor $Role).FindAll($desc,$windowItems)))) {
        if ($root.Current.Name -in 'TwinPlay','TwinPlay 播放控件') { continue }
        if (Control $root $Id) { return $root }
    }
}
function DialogClick($Dialog,[string]$Id) { (Control $Dialog $Id).GetCurrentPattern($invoke).Invoke() }
function SetBili([string]$Role,[string]$Url,[string]$Ready) {
    ClickWidget $Role ChooseMissingBilibili
    $dialog = Until { DialogWith $Role VideoUrl } "$Role Bilibili picker"
    (Control $dialog VideoUrl).GetCurrentPattern($value).SetValue($Url)
    DialogClick $dialog LoadBilibili
    try {
        $null = Until { (Control $dialog BiliFeedback).Current.Name -eq $Ready } "$Role $Ready" 50
    } catch {
        Record 'picker status at timeout' @{role=$Role; url=$Url; status=(Control $dialog BiliFeedback).Current.Name}
        throw
    }
    DialogClick $dialog UseBiliPart
    $null = Until { !(DialogWith $Role VideoUrl) } "$Role picker closed"
}
function PauseAndReadCopied {
    Activate host
    if ((Text host TogglePlay) -eq '暂停') {
        (Widget host TogglePlay).GetCurrentPattern($invoke).Invoke()
    }
    Playing host $false
    Playing guest $false
    $rows=@(EpisodeRows guest)
    Check ($rows.Count -eq 4 -and $rows[0] -like '第 1 集 B 站 · P2*' -and
        $rows[1] -like '第 2 集 空位*' -and $rows[2] -like '第 3 集 空位*' -and
        $rows[3] -eq '第 4 集 B 站番剧 · 第 5 集 · ep36425') 'guest list shape or source differs'
    Capture guest four-exact-slots
    CloseSidebar guest
    $rows
}
function Local([string]$Role,[int]$Number,[string]$Path) {
    Activate $Role
    ClickWidget $Role ChooseMissingVideo
    FileDialog $Role "为第 $Number 集选择本地视频" $Path
}
function Decoded([string]$Role,[double]$Minimum) {
    $null = Until {
        $seek = Widget $Role SeekVideo
        $seek -and $seek.GetCurrentPattern($range).Current.Maximum -ge $Minimum
    } "$Role decoded video" 50
}
function At([string]$Role,[double]$Seconds,[double]$Tolerance=.7) {
    $null = Until { [Math]::Abs((Position $Role)-$Seconds) -le $Tolerance } "$Role at $Seconds" 20
}
function Playing([string]$Role,[bool]$Wanted) {
    $expected = if ($Wanted) {'暂停'} else {'播放'}
    $null = Until { (Text $Role TogglePlay) -eq $expected } "$Role playing=$Wanted" 15
}
function JoinRoom([string]$Role,[bool]$AsHost) {
    Panel $Role ShowMembers Submit
    $mode = if ($AsHost) {'HostMode'} else {'JoinMode'}
    (Present $Role $mode).GetCurrentPattern($selection).Select()
    (Present $Role Nickname).GetCurrentPattern($value).SetValue($names[$Role])
    if (!$AsHost) { (Present $Role HostAddress).GetCurrentPattern($value).SetValue($session.address) }
    ClickWidget $Role Submit
    $null = Until { Present $Role ExitRoom } "$Role joined" 18
}
function Members([string]$Role,[int]$Count) {
    $expected = if ($Count -eq 0) {'房间'} else {"房间成员，$Count 人"}
    $null = Until { (Text $Role ShowMembers) -eq $expected } "$Role has $Count members"
}
function MemberList([string]$Role,[string]$Id) {
    $match=[Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty,$Id)
    (ChromeFor $Role).FindAll($desc,$match)
}
function Labels([string]$Role) { MemberList $Role MemberSource | ForEach-Object { $_.Current.Name } }
function MemberButton([string]$Role,[string]$Id,[string]$Label) {
    $btn=Until { MemberList $Role $Id | Where-Object { $_.Current.Name -eq $Label } |
        Select-Object -First 1 } "$Role $Label"
    Check ($btn.Current.IsEnabled) "$Label is disabled"
    $btn.GetCurrentPattern($invoke).Invoke()
}
function CopyFromHost {
    Panel guest ShowMembers ExitRoom
    $before = @(Log guest 'PLAYLIST_COPIED').Count
    MemberButton guest MemberCopyPlaylist "同步分集表 · $($names.host)"
    $null = Until { (Text guest Feedback) -eq '已同步 4 格到本机分集表。' -and
        @(Log guest 'PLAYLIST_COPIED').Count -gt $before } 'guest copied exactly four'
    CloseSidebar guest
}
function Log([string]$Role,[string]$Pattern) {
    $p=Get-ChildItem -LiteralPath $session.logDirectory -Filter "*-$($session.processes.$Role.id).log" | Select-Object -First 1
    if ($p) { Select-String -LiteralPath $p.FullName -Pattern $Pattern | ForEach-Object Line }
}
function SeekPosition([string]$Role,[double]$Seconds) {
    Activate $Role
    MovePointer $Role
    $seek=Until { Present $Role SeekVideo } "$Role seek"
    $seek.GetCurrentPattern($range).SetValue($Seconds)
    At $Role $Seconds
}
function SetSkip([int]$Seconds) {
    Panel host ShowMore SkipSettings
    ClickWidget host SkipSettings
    $modal=Until { DialogWith host IntroDuration } 'intro duration'
    (Control $modal IntroDuration).GetCurrentPattern($value).SetValue([string]$Seconds)
    DialogClick $modal SaveIntroDuration
    $null=Until { !(DialogWith host IntroDuration) } 'intro dialog closed'
    if (Present host CloseMore) { ClickWidget host CloseMore }
}
function CheckOldHello {
    $client = [Net.Sockets.TcpClient]::new([Net.Sockets.AddressFamily]::InterNetwork)
    try {
        $client.ReceiveTimeout=5000
        $client.Connect($session.address,$session.port)
        $stream=$client.GetStream()
        $reader=[IO.BinaryReader]::new($stream,[Text.Encoding]::UTF8,$true)
        $writer=[IO.BinaryWriter]::new($stream,[Text.Encoding]::UTF8,$true)
        try {
            $writer.Write([int]5)
            $writer.Write([byte]1)
            $writer.Write([int]7)
            $writer.Flush()
            Check ($reader.ReadInt32() -eq 1 -and $reader.ReadByte() -eq 8) 'v7 hello did not receive Incompatible'
        } finally { $reader.Dispose(); $writer.Dispose() }
    } finally { $client.Dispose() }
    Members host 3
    Record 'live TCP room sends Incompatible for protocol 7' @{previous=7;candidate=8}
}
function Cleanup {
    foreach ($entry in $session.processes.PSObject.Properties) {
        $p=Get-Process -Id $entry.Value.id -ErrorAction SilentlyContinue
        if ($p -and $p.Path -eq $session.exe -and $p.StartTime.ToUniversalTime() -ge
            ([DateTimeOffset]$session.startedUtc).UtcDateTime.AddSeconds(-2)) {
            $null=$p.CloseMainWindow()
            if (!$p.WaitForExit(8000)) { throw "Test PID $($p.Id) still open" }
        }
    }
    $listeners=@([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object Port -eq $session.port)
    Check ($listeners.Count -eq 0) 'test room still listening'
    Record 'candidate windows closed and test port free' @{port=$session.port; pids=$session.processes}
}

try {
    switch ($Stage) {
        Prepare {
            foreach ($role in 'host','guest','existing') {
                $null=Until { Present $role ChooseMissingVideo } "$role solo entry"
                Members $role 0
            }
            AddGaps host 4
            SetBili host 'https://www.bilibili.com/video/BV1Kb411W75N/?p=2' 'P2 已就绪'
            Decoded host 65
            SwitchSlot host 2
            Local host 2 $clip
            Decoded host 349
            SwitchSlot host 4
            SetBili host 'https://www.bilibili.com/bangumi/play/ep36425' '第 5 集 已就绪'
            Decoded host 300
            SwitchSlot host 1
            Decoded host 65
            AddGaps guest 6
            Local guest 1 $otherClip
            Decoded guest 11
            AddGaps existing 2
            Local existing 1 $clip
            Decoded existing 349
            SetSkip 8
            SeekPosition host 7
        }
        Join {
            $before = Position host
            foreach ($role in 'host','guest','existing') {
                if ((Text $role ShowMembers) -eq '房间') { JoinRoom $role ($role -eq 'host') }
            }
            At host $before .26
            foreach ($role in 'host','guest','existing') { Members $role 3; CloseSidebar $role }
            At guest $before .7
            At existing $before .7
            Playing host $false
            Check (!(Widget guest SeekVideo).Current.IsEnabled) 'guest should initially follow'
            Record 'solo P2 opens room from paused time; 3 real video players' @{before=$before; host=(Position host); guest=(Position guest); existing=(Position existing)}
            Panel guest ShowMembers ExitRoom
            $null=Until { (@(Labels guest) -join '|') -eq 'B 站投稿 · P2 · BV1Kb411W75N|本地|本地' } 'all three source labels'
            Capture guest three-members
            CloseSidebar guest
            CheckOldHello
        }
        Copy {
            $donorBefore=@(EpisodeRows host); CloseSidebar host
            $guestBefore=@(EpisodeRows guest); CloseSidebar guest
            $otherBefore=@(EpisodeRows existing | Select-Object -First 2); CloseSidebar existing
            Check ($guestBefore.Count -eq 6 -and $guestBefore[0] -like '*Episode02*') 'guest prior list did not contain six different slots'
            Check ($donorBefore[0] -like '第 1 集 B 站 · P2*' -and $donorBefore[1] -like '*Episode01*' -and
                $donorBefore[2] -like '第 3 集 空位*' -and $donorBefore[3] -like '第 4 集 B 站番剧 · 第 5 集*') 'donor fixture differs'
            Activate host
            MovePointer host
            ClickWidget host TogglePlay
            Playing host $true
            $atClick=Position host
            CopyFromHost
            $null=Until {
                (Log guest 'BILI_PLAYER_OPENED slot=1 .*bv=BV1Kb411W75N p=2 ') -and
                (Position guest) -gt ($atClick+.5) -and
                [Math]::Abs((Position guest)-(Position host)) -lt 1.25
            } 'guest decoded exact P2 at latest moving room time' 42
            Check (!(Widget guest SeekVideo).Current.IsEnabled) 'copy gave following guest playback permission'
            Record 'copy starts P2 at latest playing room time' @{
                whenClicked=$atClick; host=(Position host);guest=(Position guest);existing=(Position existing);
                decode=@(Log guest 'BILI_PLAYER_OPENED slot=1 .*bv=BV1Kb411W75N p=2 ')
            }
            Capture guest p2-after-copy
            $guestAfter=@(PauseAndReadCopied)
            $donorAfter=@(EpisodeRows host); CloseSidebar host
            $otherAfter=@(EpisodeRows existing | Select-Object -First 2); CloseSidebar existing
            Check (($donorBefore[0..3] -join '|') -eq ($donorAfter[0..3] -join '|')) 'donor playlist changed'
            Check (($otherBefore -join '|') -eq ($otherAfter -join '|')) 'third local playlist changed'
            Record 'exact four slots, donor and third party unchanged' @{
                donor=$donorAfter; oldGuest=$guestBefore; copiedGuest=$guestAfter; third=$otherAfter
            }

        }
        CaptureCopied {
            Record 'exact four recipient slots captured from the candidate windows' @(PauseAndReadCopied)
        }
        Switch {
            SwitchSlot host 2
            FollowSlot guest 2
            Decoded host 349
            $null=Until { (Text guest MediaMessage) -like '*第 2 集*' } 'guest missing slot two'
            Local guest 2 $clip
            Decoded guest 349
            Panel guest ShowMembers ExitRoom
            $null=Until { (@(Labels guest) -join '|') -eq '本地|本地|缺片' } 'roles reflect slot two'
            Capture guest donor-currently-local
            CopyFromHost
            $null=Until { Present guest ChooseMissingVideo } 'copy replaces current local with missing'
            Capture guest copy-missing-slot
            SeekPosition host 77
            Local guest 2 $clip
            Decoded guest 349
            At guest 77
            Playing host $false
            Playing guest $false
            Record 'copy available on donor local slot; missing recipient fills at latest time' @{
                host=(Position host);guest=(Position guest); copies=@(Log guest 'PLAYLIST_COPIED')
            }
            Capture guest filled-slot-two

            SwitchSlot host 3
            FollowSlot guest 3
            Panel guest ShowMembers ExitRoom
            $null=Until { (@(Labels guest) -join '|') -eq '缺片|缺片|缺片' } 'all missing slot three'
            Capture guest donor-currently-missing
            CopyFromHost
            SwitchSlot host 4
            FollowSlot guest 4
            Decoded host 300
            Decoded guest 300
            SeekPosition host 85
            At guest 85 1.0
            Panel guest ShowMembers ExitRoom
            $null=Until { (@(Labels guest) -join '|') -eq '正版番剧 · 第 5 集 · ep36425|正版番剧 · 第 5 集 · ep36425|缺片' } 'exact official episode labels'
            Capture guest episode-five-member-labels
            CloseSidebar guest
            Capture guest episode-five-picture
            $epLog=@(Log guest 'BILI_PLAYER_OPENED slot=4 .*source=ep36425')
            Check ($epLog.Count -gt 0) 'official ep36425 did not decode'
            Record 'copy offered on donor missing slot; actual episode five at room time' @{host=(Position host);guest=(Position guest); decode=$epLog}
        }
        Finish {
            Panel host ShowMembers ExitRoom
            MemberButton host MemberPermission "授予控制 · $($names.guest)"
            $null=Until { (Widget guest SeekVideo).Current.IsEnabled } 'guest allowed to control'
            SeekPosition guest 97
            At host 97 1
            Panel host ShowMembers ExitRoom
            MemberButton host MemberPermission "收回控制 · $($names.guest)"
            $null=Until { !(Widget guest SeekVideo).Current.IsEnabled } 'guest follows again'
            CloseSidebar host
            $before=Position host
            Activate host
            (Until { Present host ShowMembers } 'host room button').SetFocus()
            NativeKey host 79
            At host ($before+8) 1
            At guest ($before+8) 1
            Record 'guest seek and host O work with granted and reclaimed permission' @{host=(Position host);guest=(Position guest)}
            Panel existing ShowMembers ExitRoom
            ClickWidget existing ExitRoom
            Members existing 0
            Members host 2
            Members guest 2
            Panel host ShowMembers ExitRoom
            $null=Until { @(Labels host).Count -eq 2 } 'member rows removed from host'
            Capture host remaining-member-labels
            Panel guest ShowMembers ExitRoom
            $before=Position guest
            ClickWidget guest ExitRoom
            Members guest 0
            At guest $before 1
            Check ((Widget guest SeekVideo).Current.IsEnabled) 'solo after leaving lacks control'
            Members host 1
            CloseSidebar guest
            Capture guest solo-keeps-episode-five
            Record 'leave preserves current web frame and time; roster shrinks' @{before=$before;after=(Position guest)}
        }
        Account {
            Panel guest ShowMore RoomLogin
            $null=Until { (Text guest RoomLogin) -eq '登录 B 站' } 'anonymous account label'
            ClickWidget guest RoomLogin
            $dialog=Until { DialogWith guest ReturnFromBilibiliLogin } 'official login separate window' 20
            DialogClick $dialog ReturnFromBilibiliLogin
            $null=Until { !(DialogWith guest ReturnFromBilibiliLogin) } 'returned from official login'
            Panel guest ShowMore RoomLogin
            Check ((Text guest RoomLogin) -eq '登录 B 站') 'anonymous account label changed after return'
            $null=Until { (Log guest 'BILI_ACCOUNT_REFRESH signed-out') } 'official account rechecked after return' 15
            Capture guest anonymous-account-entry
            Record 'anonymous official account check and refresh after returning' @(Log guest 'BILI_ACCOUNT')
        }
        Cleanup { Cleanup }
    }
} catch {
    Record 'stage failed' @{stage=$Stage; error=$_.Exception.Message; line=$_.ScriptStackTrace}
    throw
}
