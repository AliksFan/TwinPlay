. (Join-Path $PSScriptRoot '../preview30/Test-RelayRoom.ps1')

function Initialize-Preview28Scenario {
    if ($Case -eq 'RoomCodeBilibili') {
        Set-FixtureProfile28 host @([ordered]@{ Bvid='BV1Kb411W75N'; Part=2; Cid=0; EpisodeId=0; SeasonId=0 })
        Set-FixtureProfile28 guest @($null,$null,$null)
        return
    }
    Set-FixtureProfile28 host @((LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E01.mp4')),
        $null, (LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E03.mp4')), $null)
    foreach ($role in 'guest','observer') {
        Set-FixtureProfile28 $role @($null,$null,$null,$null,$null,$null)
    }
    Set-FixtureProfile28 newcomer @((LocalSlot-28 (Join-Path $FixtureDirectory 'Series B - E02.mp4')))
}

function Start-Directory31 {
    $fixture = Join-Path $PSScriptRoot 'controlled_directory.py'
    $arguments = '--room-code-db "{0}" --omit-file "{1}"' -f (Join-Path $OutputDirectory 'rooms.sqlite3'), $omitFile
    Start-LocalRelay30 $fixture $arguments
}

function DirectoryLog31([string]$Pattern) {
    Get-ChildItem -LiteralPath $OutputDirectory -Filter 'relay-*.stdout' | ForEach-Object {
        Select-String -LiteralPath $_.FullName -Pattern $Pattern | ForEach-Object Line
    }
}

function Submit31([string]$Role, [string]$Code) {
    Open-29 $Role ShowMembers CreateRoom
    (Widget-28 $Role Nickname).GetCurrentPattern($value).SetValue("QA-$Role")
    if ($Role -eq 'host') {
        Check-28 (!(Present $Role RelayTransportMode) -and !(Present $Role RadminTransportMode)) 'Manual transport selection is visible.'
        RoomAction30 $Role CreateRoom
    } else {
        (Widget-28 $Role RoomCodeInput).GetCurrentPattern($value).SetValue($Code)
        RoomAction30 $Role JoinRoom
    }
}

function RoomNumber31([switch]$OpenPanel) {
    if ($OpenPanel) { Open-29 host ShowMembers RoomCode }
    Check-28 ((Widget-28 host CopyRoomCode).Current.IsEnabled) 'Room code copy action is disabled.'
    $number = (Widget-28 host RoomCode).GetCurrentPattern($value).Current.Value
    Check-28 ($number -cmatch '\A[0-9]{8}\z') 'Host UI did not show an eight-digit room code.'
    $number
}

function Wait-MemberPath31([string]$Viewer, [string]$Member, [string]$Path) {
    Open-29 $Viewer ShowMembers Members
    $name = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty,'MemberName'),
        [Windows.Automation.PropertyCondition]::new($uia::NameProperty,"QA-$Member"))
    $connection = [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty,'MemberConnection')
    $members = [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty,'Members')
    $tree = [Windows.Automation.TreeWalker]::RawViewWalker
    $null = Until {
        $chrome = ChromeFor $Viewer
        $list = if ($chrome) { $chrome.FindFirst($desc,$members) }
        if (!$list) { return }
        $names = @($list.FindAll($desc,$name))
        if ($names.Count -ne 1) { return }
        for ($parent = $tree.GetParent($names[0]); $parent -and $parent.Current.AutomationId -ne 'Members'; $parent = $tree.GetParent($parent)) {
            $match = $parent.FindFirst($desc,$connection)
            if ($match) { return ($match.Current.Name -eq $Path) }
        }
    } "$Viewer lists $Member once with path $Path" 15
}

function Connections31([string]$Role) {
    @(Get-NetTCPConnection -OwningProcess (ProcessFor $Role).Id -State Established -ErrorAction SilentlyContinue)
}

function HasDirectorySocket31([string]$Role) {
    [bool](Connections31 $Role | Where-Object RemotePort -eq ([int]$env:TWINPLAY_RELAY_PORT))
}

function HasHostLoopbackSocket31([string]$Role) {
    $hostSockets = @(Connections31 host | Where-Object {
        $_.LocalAddress -eq '127.0.0.1' -and $_.RemoteAddress -eq '127.0.0.1'
    })
    foreach ($clientSocket in @(Connections31 $Role)) {
        if ($clientSocket.LocalAddress -eq '127.0.0.1' -and $clientSocket.RemoteAddress -eq '127.0.0.1' -and
            ($hostSockets | Where-Object { $_.LocalPort -eq $clientSocket.RemotePort -and $_.RemotePort -eq $clientSocket.LocalPort })) {
            return $true
        }
    }
    $false
}

function Wait-Feedback31([string]$Role, [string]$Pattern) {
    Until {
        $label = Present $Role Feedback
        if ($label -and $label.Current.Name -match $Pattern) { $label.Current.Name }
    } "$Role feedback matching $Pattern" 20
}

function Wait-PlayPermission31([string]$Role, [bool]$Allowed) {
    $null = Until {
        Wake-29 $Role
        $button = Present $Role TogglePlay
        if ($button -and $button.Current.IsEnabled -eq $Allowed) { $true }
    } "$Role playback permission equals $Allowed" 18
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    Submit31 host
    $number = RoomNumber31
    if ($Case -eq 'RoomCodeBilibili') {
        Submit31 guest $number
        $null = Widget-28 guest ExitRoom
        ExpectSlots-28 guest @('BV1Kb411W75N/2')
        Wait-MemberPath31 host guest '同机'
        foreach ($role in 'host','guest') {
            $null = Until { Log-28 $role 'BILI_PLAYER_OPENED slot=1 .*p=2 .*frame=[1-9]' } "$role decodes Bilibili video" 75
        }
        Seek30 host 9
        $applied = @(Until { Log-28 guest 'BILI_PLAYER_APPLIED slot=1 .*target=9\.000 .*playing=False' } 'guest Bilibili decoder seeks while paused' 25)[-1]
        Record-28 'Both anonymous Bilibili players decoded their own stream and the guest followed a paused room seek' $applied
        Exit30 host
        $null = Until { Log-28 guest 'GUEST_ROOM_ENDED' } 'anonymous Bilibili guest receives closure'
        return
    }
    $unknown = if ($number -eq '00000000') { '00000001' } else { '00000000' }
    Submit31 newcomer $unknown
    $null = Wait-Feedback31 newcomer '房间.*(找不到|无效|不可用|检查|重试|已结束|不存在)'
    ExpectSlots-28 newcomer @('Series B - E02.mp4')
    Check-28 (!(Log-28 newcomer 'GUEST_PLAYLIST_APPLIED ')) 'A failed room lookup changed the newcomer library.'

    Submit31 observer ($number.Insert(4, ' '))
    $null = Widget-28 observer ExitRoom
    $null = Until { HasHostLoopbackSocket31 observer } 'host and observer own paired loopback sockets' 15
    Check-28 (!(HasDirectorySocket31 observer)) 'The direct observer has a persistent connection to the directory.'
    Check-28 (!(DirectoryLog31 '^relay join requested$')) 'A direct lookup generated an unnecessary relay join.'
    $null = Until { DirectoryLog31 'lookup route=advertised relay_members=0 relay_offers=0' } 'direct lookup consumed no relay slot'

    $null = New-Item -ItemType File -Path $omitFile
    Submit31 guest $number
    $null = Widget-28 guest ExitRoom
    $null = Until { HasDirectorySocket31 guest } 'fallback guest owns a persistent relay socket' 15
    Check-28 (!(HasHostLoopbackSocket31 guest)) 'The controlled fallback guest owns a direct socket.'
    $null = Until { Log-28 host 'HOST_ROSTER members=3\b' } 'host and exactly two guests'
    foreach ($role in 'guest','observer') {
        ExpectSlots-28 $role @('_','_','_','_')
        Check-28 (@(Log-28 $role 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) "$role must import the host table once."
    }
    Wait-MemberPath31 host guest '云中转'
    Wait-MemberPath31 host observer '同机'
    Record-28 'Room code admits one loopback guest and one relay guest using the normal UI' @{
        directPeerSocket=$true; relayGuestSocket=$true; lookupUsesNoOffer=$true; members=3
    }

    FillCurrent30 guest 1 'Series B - E02.mp4'
    FillCurrent30 observer 1 'Series A - E03.mp4'
    Wait-PlayPermission31 guest $false
    Seek30 host 11
    $positions = [ordered]@{}
    foreach ($role in 'host','guest','observer') { $positions[$role] = AssertRoomPosition30 $role 11 }
    Record-28 'Host seek moved the three local decoders' $positions

    Permission30 $true
    Permission30 $true -Member observer
    Seek30 guest 14
    $null = AssertRoomPosition30 host 14
    $null = AssertRoomPosition30 observer 14
    Seek30 observer 16
    $null = AssertRoomPosition30 host 16
    $null = AssertRoomPosition30 guest 16
    Record-28 'Both guests can control the same room after separate grants'
    foreach ($role in 'host','guest','observer') { Mute30 $role }
    RoomAction30 host TogglePlay
    $null = Until { Log-28 guest 'GUEST_PLAYBACK .*playing=True .*slot=1 ' } 'fallback guest starts playback'
    Wake-29 guest
    $before = Position guest
    $script:relay.Kill()
    Check-28 ($script:relay.WaitForExit(5000)) 'The isolated directory did not stop.'
    $null = Until { !(HasDirectorySocket31 guest) } 'the fallback guest loses its relay socket'
    Start-Sleep -Seconds 2
    Wake-29 guest
    $offline = Position guest
    Check-28 ($offline -gt ($before + 1)) 'The offline guest decoder stopped advancing.'

    Submit31 newcomer $number
    $feedback = Wait-Feedback31 newcomer '暂时不可用.*稍后重试'
    ExpectSlots-28 newcomer @('Series B - E02.mp4')
    Check-28 (!(Log-28 newcomer 'GUEST_PLAYLIST_APPLIED ')) 'The offline room lookup changed the newcomer library.'
    Permission30 $false -Disconnected
    RoomAction30 host TogglePlay
    Seek30 host 19
    $direct = AssertRoomPosition30 observer 19
    Check-28 (HasHostLoopbackSocket31 observer) 'The established loopback socket vanished during directory downtime.'
    Record-28 'Stopping only the test directory leaves a direct guest synchronized and gives a new guest retry feedback' @{
        directPosition=$direct; newGuestFeedback=$feedback; relayPositionBefore=$before; relayPositionOffline=$offline
    }

    RoomAction30 host NextEpisode
    $null = Until { Log-28 host 'PLAYER_OPENED slot=3 ' } 'host decodes episode three before restoring the service'
    RoomAction30 host ShowMore
    RoomAction30 host PlaybackRate
    $rateChoice = [Windows.Automation.PropertyCondition]::new($uia::NameProperty, ('1.5' + [char]0x00D7))
    $rate = Until { $chrome = ChromeFor host; if ($chrome) { $chrome.FindFirst($desc, $rateChoice) } } '1.5x rate choice'
    $rate.GetCurrentPattern($invoke).Invoke()
    RoomAction30 host CloseMore
    Seek30 host 21
    $state = @(Until { Log-28 host 'HOST_PLAYBACK .*Seek .*playing=False position=21\.000 slot=3 .*rate=1\.5 ' } 'latest host state')[-1]

    $script:relay = Start-Directory31
    $null = Until { HasHostLoopbackSocket31 guest } 'the former fallback guest reselects loopback after disconnection' 38
    $null = Until { Log-28 guest 'GUEST_MEMBER_RESUMED path=Loopback' } 'the fallback guest resumes the same membership over loopback'
    $null = Until { Log-28 guest 'GUEST_PLAYBACK .*playing=False position=21\.000 slot=3 .*rate=1\.5 ' } 'resumed guest receives current state' 35
    ExpectSlots-28 guest @('Series B - E02.mp4','_','_','_')
    Check-28 (@(Log-28 guest 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) 'Recovered guest reapplied the host table.'
    Check-28 ((RoomNumber31 -OpenPanel) -ceq $number) 'Room code changed after the directory restarted.'
    Wait-MemberPath31 host guest '同机'
    FillCurrent30 guest 3 'Series B - E02.mp4'
    $recovered = AssertRoomPosition30 guest 21
    Wait-PlayPermission31 guest $false
    $rateApplied = @(Until { Log-28 guest 'VLC_PLAYER_RATE slot=3 requested=1\.5 actual=1\.5' } 'resumed decoder rate')[-1]
    Record-28 'The same guest rejoined through loopback with the current episode, position, speed and revoked permission' @{
        hostState=$state; recoveredPosition=$recovered; decoderRate=$rateApplied; importedOnce=$true; existingFill=$true; codeUnchanged=$true
    }

    Exit30 host
    foreach ($role in 'guest','observer') {
        $null = Until { Log-28 $role 'GUEST_ROOM_ENDED' } "$role receives the room-ended message" 18
    }
    Submit31 newcomer $number
    $null = Wait-Feedback31 newcomer '房间.*(找不到|无效|不可用|检查|重试|已结束|不存在)'
    ExpectSlots-28 newcomer @('Series B - E02.mp4')
    Check-28 (!(Present newcomer ExitRoom)) 'A closed room accepted the old code.'
    Record-28 'The normal close ends the sessions and the old code is no longer accepted'
}
