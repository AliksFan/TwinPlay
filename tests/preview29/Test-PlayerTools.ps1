function Initialize-Preview28Scenario {
    $e1 = LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E01.mp4')
    $e3 = LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E03.mp4')
    $e4 = LocalSlot-28 (Join-Path $FixtureDirectory 'Series B - E02.mp4')
    switch -Wildcard ($Case) {
        Toolbar {
            $one = Join-Path $OutputDirectory 'Series A S01E01.mp4'
            $three = Join-Path $OutputDirectory 'Series A S01E03.mp4'
            Copy-Item -LiteralPath $e1.FilePath -Destination $one
            Copy-Item -LiteralPath $e3.FilePath -Destination $three
            Set-FixtureProfile28 host @((LocalSlot-28 $three),(LocalSlot-28 $one))
        }
        VLC { Set-FixtureProfile28 host @($e1) }
        'BulkExisting*' { Set-FixtureProfile28 host @($null,$e4) }
        BulkSingle { Set-FixtureProfile28 host @($null,$e4) }
        'Room*' { Set-FixtureProfile28 host @($e1,$null,$e3,$e4) }
    }
}

function Post-29([string]$Role,[IntPtr]$Handle,[uint32]$Message,[int]$Argument = 0,[int]$Data = 0) {
    Check-28 ((WindowPid $Handle) -eq (ProcessFor $Role).Id) "$Role does not own the target window."
    Check-28 ([TwinPlayAcceptanceWindow]::PostMessage($Handle,$Message,[IntPtr]$Argument,[IntPtr]$Data)) "PostMessage $Message failed"
}

function Wake-29([string]$Role) {
    $null = Until { WindowFor $Role } "$Role window"
    $chrome = Until { ChromeFor $Role } "$Role overlay HWND" 30
    if (!(Present $Role ShowEpisodes)) {
        $handle = [IntPtr]$chrome.Current.NativeWindowHandle
        Post-29 $Role $handle 0x0204 2 ((300 -shl 16) -bor 220)
        Post-29 $Role $handle 0x0205 0 ((300 -shl 16) -bor 220)
        $null = Widget-28 $Role ShowEpisodes
    }
}

function Wait-Cinema-29([string]$Role) {
    $null = Until {
        $root = WindowFor $Role
        if ($root) { ChromeFor $Role }
    } "$Role returns to player controls" 22
}

function Open-29([string]$Role,[string]$Button,[string]$Target) {
    Wake-29 $Role
    if (!(Present $Role $Target)) { ClickWidget $Role $Button }
    $null = Widget-28 $Role $Target
}

function Capture-29([string]$Role,[string]$Label,[string]$PickerItem) {
    $handle = if ($PickerItem) { PickerHandle-29 $Role } else { [IntPtr](ChromeFor $Role).Current.NativeWindowHandle }
    if ($handle -ne [IntPtr]::Zero) {
        Check-28 ((WindowPid $handle) -eq (ProcessFor $Role).Id) 'Screenshot handle belongs to a different process.'
        try {
            $null = ShotWindow $handle "$Role-$Label"
            return "$Role-$Label.png"
        } catch {
            Record-28 "$Label capture unavailable" $_.Exception.Message
        }
    }
}

function PickerHandle-29([string]$Role) {
    $item = OwnedElement-28 $Role VideoUrl
    $walk = [Windows.Automation.TreeWalker]::RawViewWalker
    while ($item -and $item.Current.Name -ne '打开 B 站视频') { $item = $walk.GetParent($item) }
    if (!$item) { throw "Cannot identify the $Role picker window." }
    [IntPtr]$item.Current.NativeWindowHandle
}

function NativeDialog-29([string]$Role,[string]$Title,[string]$Path) {
    $owner = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
    $handle = Until {
        $dialog = [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title)
        if ($dialog -ne [IntPtr]::Zero) { $dialog }
    } "$Role native dialog $Title"
    Check-28 ((WindowPid $handle) -eq (ProcessFor $Role).Id) 'Wrong native dialog owner.'
    if ($Path) {
        if (![TwinPlayAcceptanceWindow]::SubmitFileDialog($handle,$Path)) {
            $automation = $uia::FromHandle($handle)
            $type = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::Edit)
            $field = $automation.FindAll($desc,$type) | Where-Object {
                (Visible $_) -and ($_.Current.AutomationId -in '1148','1001' -or $_.Current.Name -match '文件名|File name')
            } | Select-Object -First 1
            Check-28 ([bool]$field) "$Title has no accessible filename field."
            $field.GetCurrentPattern($value).SetValue($Path)
            (Control $automation '1').GetCurrentPattern($invoke).Invoke()
        }
    } else {
        Post-29 $Role $handle 0x0010
    }
    $null = Until { [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title) -eq [IntPtr]::Zero } "$Role closed $Title"
}

function ClosePicker-29([string]$Role) {
    Post-29 $Role (PickerHandle-29 $Role) 0x0010
    $null = Until { !(OwnedElement-28 $Role VideoUrl) } 'Bilibili picker closed'
    Wait-Cinema-29 $Role
}

function Picker-29([string]$Role,[string]$Entry,[string]$Url) {
    Wake-29 $Role
    ClickWidget $Role $Entry
    $edit = Until { OwnedElement-28 $Role VideoUrl } "$Role Bilibili URL input"
    if ($Url) {
        $edit.GetCurrentPattern($value).SetValue($Url)
        (OwnedElement-28 $Role LoadBilibili).GetCurrentPattern($invoke).Invoke()
    }
}

function AddBili-29([string]$Role,[string]$Id,[string]$Caption) {
    try {
        Until {
            $item = OwnedElement-28 $Role $Id
            if ($item -and $item.Current.IsEnabled -and $item.Current.Name -eq $Caption) { $item }
        } "$Role $Caption enabled" 55
    } catch {
        $status = (OwnedElement-28 $Role BiliFeedback).Current.Name
        Record-28 'Bilibili picker status at deadline' @{ status=$status; screenshot=(Capture-29 $Role 'picker-deadline' BiliFeedback) }
        throw
    }
}

function Toolbar-29 {
    Open-29 host ShowEpisodes EpisodeList
    $toolbar = [ordered]@{
        OpenBilibili=@('添加 B 站视频','添加 B 站视频')
        ImportFiles=@('批量选视频','批量选视频')
        OpenPlaylist=@('打开分集表','打开另存的分集表')
        SavePlaylist=@('另存分集表','将分集表另存为文件')
        PlaylistHistory=@('分集表历史','恢复最近的分集表')
        OrderPlaylist=@('自动整理','按作品和集数整理，为缺集留空')
        ClearPlaylist=@('清空分集表','清空整张表，可从历史恢复')
    }
    $row = @()
    foreach ($id in $toolbar.Keys) {
        $item = Widget-28 host $id
        $r = $item.Current.BoundingRectangle
        Check-28 ($item.Current.Name -ceq $toolbar[$id][0]) "$id accessible name"
        Check-28 ($item.Current.HelpText -ceq $toolbar[$id][1]) "$id tooltip text was '$($item.Current.HelpText)'"
        Check-28 ($r.Width -ge 38 -and $r.Height -ge 36 -and (!$row.Count -or
            ($r.Top -eq $row[0].top -and $r.Left -ge $row[-1].right))) "$id toolbar hit rectangle"
        $row += @{ id=$id; name=$item.Current.Name; tooltip=$item.Current.HelpText; top=$r.Top; left=$r.Left; right=$r.Right; height=$r.Height }
    }
    Record-28 'Seven named icon actions share one row' @{ controls=$row; screenshot=(Capture-29 host 'episode-toolbar') }

    Picker-29 host OpenBilibili
    Check-28 ([bool](OwnedElement-28 host AddBiliAll)) 'Sidebar picker needs the all-parts action.'
    ClosePicker-29 host
    ClickWidget host ImportFiles
    $selected = '"{0}" "{1}"' -f (Join-Path $OutputDirectory 'Series A S01E03.mp4'),(Join-Path $OutputDirectory 'Series A S01E01.mp4')
    NativeDialog-29 host '批量选入视频（替换本机分集表）' $selected
    Wait-Cinema-29 host
    ExpectSlots-28 host @('Series A S01E01.mp4','Series A S01E03.mp4')
    ClickWidget host OrderPlaylist
    $ordered = @('Series A S01E01.mp4','_','Series A S01E03.mp4')
    ExpectSlots-28 host $ordered
    $playlist = Join-Path $OutputDirectory 'TwinPlay.twinplaylist'
    ClickWidget host SavePlaylist
    NativeDialog-29 host '另存分集表' $playlist
    Wait-Cinema-29 host
    Check-28 (Test-Path -LiteralPath $playlist) 'Save As failed to write a playlist.'
    ClickWidget host ClearPlaylist
    ExpectSlots-28 host @()
    ClickWidget host OpenPlaylist
    NativeDialog-29 host '打开分集表' $playlist
    Wait-Cinema-29 host
    ExpectSlots-28 host $ordered
    ClickWidget host ClearPlaylist
    ExpectSlots-28 host @()
    ClickWidget host PlaylistHistory
    $restore = Until { OwnedElement-28 host RestorePlaylist1 } 'first history item'
    $restore.GetCurrentPattern($invoke).Invoke()
    ExpectSlots-28 host $ordered
    Record-28 'All seven actions ran, native video and playlist pickers had distinct results' @{ saved=$playlist; restored=$ordered }
}

function Volume-29 {
    Wake-29 host
    Check-28 (!(Present host AudioVolume)) 'Gain should initially be collapsed.'
    ClickWidget host AudioOptions
    $slider = Widget-28 host AudioVolume
    $gain = $slider.GetCurrentPattern($range)
    $gain.SetValue(60)
    $null = Until { (Widget host AudioVolumeLabel).Current.Name -eq '60' } 'visible volume label 60'
    $speaker = (Widget-28 host AudioOptions).Current.BoundingRectangle
    $track = $slider.Current.BoundingRectangle
    Check-28 ([Math]::Abs(($track.Left+$track.Width/2)-($speaker.Left+$speaker.Width/2)) -le 1) 'Volume slider should be centered over the speaker.'
    Check-28 (!(Widget host MuteAudio)) 'Legacy mute button remains in the UI.'
    $photo = Capture-29 host 'volume-60'
    ClickWidget host AudioOptions
    $null = Until { (Widget host AudioOptions).Current.Name -match '已静音' } 'speaker muted'
    Check-28 ((Present host AudioVolume) -and $gain.Current.Value -eq 60) 'Mute collapsed or changed gain.'
    $quiet = Capture-29 host 'volume-muted'
    ClickWidget host AudioOptions
    $null = Until { (Widget host AudioOptions).Current.Name -eq '本机音量' } 'speaker unmuted'
    Check-28 ((Present host AudioVolume) -and $gain.Current.Value -eq 60) 'Restore collapsed or changed gain.'
    ClickWidget host ShowEpisodes
    $null = Until { !(Present host AudioVolume) -and (Present host EpisodeList) } 'another control dismisses volume'
    ClickWidget host AudioOptions
    Check-28 ((Widget-28 host AudioVolume).GetCurrentPattern($range).Current.Value -eq 60 -and
        (Widget host AudioOptions).Current.Name -eq '本机音量') 'First click after closing toggled mute.'
    Record-28 "$Case speaker opens, mutes and restores gain 60 and stays open" @{
        normal=$photo; muted=$quiet; speakerWidth=$speaker.Width; trackWidth=$track.Width
    }
}

function Catalog-29([string]$Url) {
    $jsonPath = Join-Path $OutputDirectory 'official-catalog.json'
    for ($trial=0; $trial -lt 3; $trial++) {
        & curl.exe -fsS --max-time 10 --output $jsonPath $Url
        if ($LASTEXITCODE -eq 0) {
            $catalog = Get-Content -Raw -Encoding UTF8 -LiteralPath $jsonPath | ConvertFrom-Json
            if ($catalog.code -eq 0) { return $catalog }
        }
    }
    throw "Anonymous official catalog unavailable at $Url."
}

function Bulk-29 {
    $bangumi = $Case -like 'BulkExisting*'
    $bv = if ($Case -eq 'BulkSingle') { 'BV1xx411c7mD' } else { 'BV1Kb411W75N' }
    $url = if ($Case -eq 'BulkExistingEp') { 'https://www.bilibili.com/bangumi/play/ep29096' }
        elseif ($bangumi) { 'https://www.bilibili.com/bangumi/play/ss1540' }
        else { "https://www.bilibili.com/video/$bv/" }
    Picker-29 host ChooseMissingBilibili $url
    $null = Until { OwnedElement-28 host AddBiliAll } 'central all-parts choice visible'
    $caption = if ($bangumi) { '加入全部正片' } else { '加入全部 P' }
    $button = AddBili-29 host AddBiliAll $caption
    $photo = Capture-29 host 'all-parts-picker' AddBiliAll
    $button.GetCurrentPattern($invoke).Invoke()
    $entries = if ($bangumi) {
        $payload = Catalog-29 'https://api.bilibili.com/pgc/view/web/season?ep_id=64315'
        @($payload.result.episodes | Where-Object { $_.section_type -eq 0 -and !$_.is_view_hide } |
            ForEach-Object { "ep$($_.id):$($_.cid)" })
    } else {
        $payload = Catalog-29 "https://api.bilibili.com/x/web-interface/view?bvid=$bv"
        @($payload.data.pages | ForEach-Object { "$bv/$($_.page):$($_.cid)" })
    }
    Check-28 ($entries.Count -gt 0 -and ($Case -ne 'BulkSingle' -or $entries.Count -eq 1)) 'Unexpected official catalog size.'
    $prefix = if ($Case -eq 'BulkEmpty') { 0 } else { 2 }
    $null = Until { ((Profile-28 host).Current.Slots.Count) -eq ($entries.Count+$prefix) } 'batch persisted'
    $stored = (Profile-28 host).Current.Slots
    if ($prefix) {
        Check-28 ($null -eq $stored[0] -and [IO.Path]::GetFileName($stored[1].FilePath) -eq 'Series B - E02.mp4') 'Existing rows were overwritten.'
    }
    $actual = @(for ($i=$prefix; $i -lt $stored.Count; $i++) {
        $slot = $stored[$i]
        if ($bangumi) { "ep$($slot.EpisodeId):$($slot.Cid)" } else { "$($slot.Bvid)/$($slot.Part):$($slot.Cid)" }
    })
    Check-28 (($actual -join '|') -ceq ($entries -join '|')) 'Persisted IDs differ from official count/order.'
    Record-28 'Batch matches official catalog by ID, CID and order' @{
        firstSlot=$prefix+1; count=$entries.Count; first=$actual[0]; last=$actual[-1]; screenshot=$photo
    }
}

function Join-29([string]$Role,[switch]$HostRole) {
    Open-29 $Role ShowMembers Submit
    $mode = if ($HostRole) { 'HostMode' } else { 'JoinMode' }
    (Widget-28 $Role $mode).GetCurrentPattern($selection).Select()
    (Widget-28 $Role Nickname).GetCurrentPattern($value).SetValue("QA-$Role")
    if (!$HostRole) { (Widget-28 $Role HostAddress).GetCurrentPattern($value).SetValue($session.address) }
    ClickWidget $Role Submit
    $null = Widget-28 $Role ExitRoom
    if ($HostRole) { ClickWidget $Role ShowEpisodes } else { CloseSidebar-28 $Role }
}

function Room-29 {
    $playing = $Case -eq 'RoomPlaying'
    $stale = $Case -eq 'RoomStale'
    Join-29 host -HostRole
    Join-29 guest
    Wake-29 host
    ClickWidget host NextEpisode
    $null = Until { Log-28 host 'HOST_PLAYBACK .*NextEpisode .*slot=3\b' } 'host switched to 3'
    Wake-29 host
    ClickWidget host NextEpisode
    $null = Until { Log-28 guest 'GUEST_PLAYBACK .*slot=4\b' } 'guest followed to 4'
    ClickWidget guest ChooseMissingVideo
    NativeDialog-29 guest '为第 4 集选择本地视频' (Join-Path $FixtureDirectory 'Series B - E02.mp4')
    ExpectSlots-28 guest @('_','_','_','Series B - E02.mp4')
    Wait-Cinema-29 guest
    Wake-29 guest
    ClickWidget guest AudioOptions
    (Widget-28 guest AudioVolume).GetCurrentPattern($range).SetValue(0)
    Wake-29 host
    ClickWidget host AudioOptions
    (Widget-28 host AudioVolume).GetCurrentPattern($range).SetValue(0)
    ClickWidget host ShowEpisodes
    ClickWidget host PreviousEpisode
    $null = Until { Log-28 guest 'GUEST_PLAYBACK .*slot=3\b' } 'guest returned to empty slot 3'
    $null = Widget-28 guest ChooseMissingBilibili
    Wake-29 host
    $seek = Until {
        $slider = Present host SeekVideo
        if ($slider -and $slider.Current.IsEnabled) { $slider }
    } 'host has decoded and can seek' 20
    $seek.GetCurrentPattern($range).SetValue(9)
    $null = Until { Log-28 host 'HOST_PLAYBACK .*Seek .*position=9\.000 slot=3\b' } 'host sought to 9 seconds'
    Picker-29 guest ChooseMissingBilibili 'https://www.bilibili.com/video/BV1Kb411W75N/?p=2'
    $add = AddBili-29 guest AddBiliCurrent '加入当前 P'
    $photo = Capture-29 guest 'slot3-confirm-current-part' AddBiliCurrent
    if ($stale) {
        Wake-29 host
        ClickWidget host NextEpisode
        $null = Until { Log-28 guest 'GUEST_PLAYBACK .*slot=4\b' | Select-Object -Skip 1 } 'guest received subsequent slot 4'
    }
    if ($playing) {
        Wake-29 host
        ClickWidget host TogglePlay
        $null = Until { Log-28 guest 'GUEST_PLAYBACK .*playing=True .*slot=3\b' } 'guest received playing anchor'
    }
    $commandPattern = 'HOST_PLAYBACK .* (NextEpisode|PreviousEpisode|SwitchEpisode|Seek|Play|Pause) '
    $commandsBefore = @(Log-28 host $commandPattern)
    $add.GetCurrentPattern($invoke).Invoke()
    Wait-Cinema-29 guest
    if ($stale) {
        $null = Until { (Widget guest RoomFeedbackText).Current.Name -match '当前分集或片源已变化' } 'stale central result rejected'
        ExpectSlots-28 guest @('_','_','_','Series B - E02.mp4')
        Record-28 'Changing episodes with the picker open leaves both slots unchanged' @{ screenshot=$photo }
        return
    }
    ExpectSlots-28 guest @('_','_','BV1Kb411W75N/2','Series B - E02.mp4')
    $opened = Until { Log-28 guest 'BILI_PLAYER_OPENED slot=3 .*bv=BV1Kb411W75N p=2 .*frame=[1-9]' } 'guest decodes P2 in slot 3' 55
    $applied = Until { Log-28 guest "BILI_PLAYER_APPLIED slot=3 .*playing=$playing" } 'guest applies room playback state' 15
    $match = [regex]::Match(@($applied)[-1],'target=([\d.]+) actual=([\d.]+)')
    $target = [double]$match.Groups[1].Value
    $actual = [double]$match.Groups[2].Value
    Check-28 ($target -ge 9 -and [Math]::Abs($target-$actual) -lt $(if ($playing) { 1 } else { .27 })) "Unexpected room/player timing: $applied"
    Check-28 ((@(Log-28 host $commandPattern) -join '|') -eq ($commandsBefore -join '|')) 'Guest fill changed the host playback commands.'
    ExpectSlots-28 host @('Series A - E01.mp4','_','Series A - E03.mp4','Series B - E02.mp4')
    Open-29 guest ShowEpisodes EpisodeList
    Record-28 'Guest filled slot 3 and decoded at room time; host and existing slot 4 retained' @{
        playing=$playing; target=$target; actual=$actual; hostPlayback=$commandsBefore[-1]; decoder=$opened
        picker=$photo; resultScreenshot=(Capture-29 guest 'slot3-filled-slot4-retained')
    }
}

function Test-Preview28Scenario {
    switch -Wildcard ($Case) {
        Toolbar { Toolbar-29 }
        VLC {
            $null = Until { Log-28 host 'PLAYER_OPENED slot=1 ' } 'VLC opened' 55
            Volume-29
        }
        Bilibili {
            Picker-29 host ChooseMissingBilibili 'https://www.bilibili.com/video/BV1Kb411W75N/?p=2'
            (AddBili-29 host AddBiliCurrent '加入当前 P').GetCurrentPattern($invoke).Invoke()
            $null = Until { Log-28 host 'BILI_PLAYER_OPENED slot=1 .* p=2 ' } 'Bilibili opened' 55
            Volume-29
        }
        'Bulk*' { Bulk-29 }
        'Room*' { Room-29 }
        default { throw "Unknown preview.29 case: $Case" }
    }
}
