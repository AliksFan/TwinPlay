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

function Start-Directory31([switch]$RequireLookup) {
    $fixture = Join-Path $PSScriptRoot 'controlled_directory.py'
    $arguments = '--room-code-db "{0}" --omit-file "{1}"' -f (Join-Path $OutputDirectory 'rooms.sqlite3'), $omitFile
    if ($RequireLookup) { $arguments += ' --require-lookup-before-join' }
    if ($Case -eq 'RoomCodeWan') {
        $arguments += ' --reject-wan-file "{0}"' -f $rejectWanFile
    }
    if ($Case -like 'ChatEcs*') {
        $arguments += ' --fault-file "{0}"' -f (Join-Path $OutputDirectory 'ecs-fault')
    }
    if ($Case -like 'MemberRoutes*') {
        $arguments += ' --route-report-fault "{0}"' -f (Join-Path $OutputDirectory 'first-route-report')
    }
    if ($Case -like 'ProbeBoundary*') {
        $arguments += " --probe-boundary $env:TP31_PROBE_BOUNDARY"
    }
    Start-LocalRelay30 $fixture $arguments
}

function DirectoryLog31([string]$Pattern) {
    Get-ChildItem -LiteralPath $OutputDirectory -Filter 'relay-*.stdout' | ForEach-Object {
        Select-String -LiteralPath $_.FullName -Pattern $Pattern | ForEach-Object Line
    }
}

function MemberRoutes31 {
    foreach ($line in (DirectoryLog31 '^MEMBER_ROUTE ')) {
        Check-28 ($line -cmatch '^MEMBER_ROUTE time=(?<time>[0-9T:Z.\-]+) room=(?<room>[0-9a-f]{32}) member=(?<member>[0-9a-f]{32}) host_tick=(?<tick>[0-9.e+\-]+) route=(?<route>loopback|lan|radmin|relay)$') 'Unexpected member route log fields.'
        $tick = [double]::Parse($Matches.tick, [Globalization.CultureInfo]::InvariantCulture)
        [pscustomobject]@{ time=$Matches.time; room=$Matches.room; member=$Matches.member; host_tick=$tick; route=$Matches.route }
    }
}

function PersistedMemberRoutes31([string]$Evidence) {
    $serverPath = Join-Path $PSScriptRoot '../../relay/server.py'
    $db = Join-Path $OutputDirectory 'rooms.sqlite3'
    $rows = @(& $env:TP30_TEST_PYTHON $serverPath routes --room-code-db $db)
    Check-28 ($LASTEXITCODE -eq 0) 'The read-only relay history query failed.'
    if ($Evidence) {
        $rows | Set-Content -LiteralPath (Join-Path $OutputDirectory "$Evidence.jsonl") -Encoding UTF8
    }
    $rows | ForEach-Object { ConvertFrom-Json $_ }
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
    $null = Until {
        (MemberRouteText31 $Viewer $Member 'MemberConnection') -eq $Path
    } "$Viewer lists $Member once with path $Path" 15
}

function MemberRouteText31([string]$Viewer, [string]$Member, [string]$AutomationId) {
    Open-29 $Viewer ShowMembers Members
    $name = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty,'MemberName'),
        [Windows.Automation.PropertyCondition]::new($uia::NameProperty,"QA-$Member"))
    $connection = [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty,$AutomationId)
    $members = [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty,'Members')
    $tree = [Windows.Automation.TreeWalker]::RawViewWalker
    $chrome = ChromeFor $Viewer
    $list = if ($chrome) { $chrome.FindFirst($desc,$members) }
    if (!$list) { return }
    $names = @($list.FindAll($desc,$name))
    if ($names.Count -ne 1) { return }
    for ($parent = $tree.GetParent($names[0]); $parent -and $parent.Current.AutomationId -ne 'Members'; $parent = $tree.GetParent($parent)) {
        $match = $parent.FindFirst($desc,$connection)
        if ($match) { return $match.Current.Name }
        if ($parent.Current.AutomationId -eq 'MemberCard') { return }
    }
}

function Connections31([string]$Role) {
    @(Get-NetTCPConnection -OwningProcess (ProcessFor $Role).Id -State Established -ErrorAction SilentlyContinue)
}

function HasDirectorySocket31([string]$Role) {
    [bool](Connections31 $Role | Where-Object RemotePort -eq ([int]$env:TWINPLAY_RELAY_PORT))
}

function HasHostLoopbackSocket31([string]$Role) {
    HasHostDirectSocket31 $Role '127.0.0.1'
}

function HasHostDirectSocket31([string]$Role, [string]$Address) {
    $hostSockets = @(Connections31 host | Where-Object {
        $_.LocalAddress -eq $Address -and $_.RemoteAddress -eq $Address
    })
    foreach ($clientSocket in @(Connections31 $Role)) {
        if ($clientSocket.LocalAddress -eq $Address -and $clientSocket.RemoteAddress -eq $Address -and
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

function Test-RouteReconnect31([string]$Number, [object[]]$InitialRoutes) {
    $script:relay.Kill()
    Check-28 ($script:relay.WaitForExit(5000)) 'The isolated directory did not stop.'
    $null = Until { Log-28 guest 'GUEST_MEMBER_RECONNECTING' } 'relay guest reconnecting'
    Check-28 (HasHostLoopbackSocket31 observer) 'The direct observer lost the room during the directory outage.'
    Seek30 host 11
    $null = Until { Log-28 observer 'GUEST_PLAYBACK .*position=11\.000 ' } 'direct observer receives the seek during directory outage'

    $script:relay = Start-Directory31 -RequireLookup
    $null = Until { Log-28 guest 'GUEST_MEMBER_RESUMED path=Relay' } 'the same membership resumes on the relay'
    $null = Until { HasHostLoopbackSocket31 guest } 'the resumed guest switches to loopback' 38
    $null = Until { Log-28 guest 'GUEST_UPGRADE_STABLE path=Loopback' } 'the resumed guest verifies its loopback connection'
    $null = Until { Log-28 guest 'GUEST_PLAYBACK .*position=11\.000 ' } 'resumed guest receives the latest position'
    Check-28 (@(Log-28 guest 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) 'Recovered guest reapplied the host table.'
    Check-28 ((RoomNumber31 -OpenPanel) -ceq $Number) 'Room code changed after the directory restarted.'
    Wait-MemberPath31 host guest '同机'
    Record-28 'The relay member resumed over a real loopback socket and received the latest state' @{
        directObserverRetained=$true; latestPosition=11; importedOnce=$true; codeUnchanged=$true
    }
    Exit30 host
    foreach ($role in 'guest','observer') {
        $null = Until { Log-28 $role 'GUEST_ROOM_ENDED' } "$role receives the room-ended message" 18
    }
    Submit31 newcomer $Number
    $null = Wait-Feedback31 newcomer '房间.*(找不到|无效|不可用|检查|重试|已结束|不存在)'
    Check-28 (!(Present newcomer ExitRoom)) 'A closed room accepted the old code.'

    if ($Case -eq 'RoomCodeRoutes') {
        $rows = @(Until {
            $routes = @(MemberRoutes31)
            if ($routes.Count -ge 5) { $routes }
        } 'same guest resumes via relay and switches to loopback')
        $observerMember = ($InitialRoutes | Where-Object route -eq 'loopback').member
        $relayMember = ($InitialRoutes | Where-Object member -ne $observerMember).member
        $switched = @($rows | Where-Object member -eq $relayMember | Sort-Object host_tick)
        Check-28 ($rows.Count -eq 5 -and @($rows.room | Sort-Object -Unique).Count -eq 1 -and
            @($rows | Where-Object member -eq $observerMember).Count -eq 2 -and
            ($switched.route -join ',') -ceq 'relay,relay,loopback' -and
            $switched[0].host_tick -lt $switched[1].host_tick -and $switched[1].host_tick -lt $switched[2].host_tick) 'The same member must resume through relay before switching in host admission order.'
        Record-28 'The same room records both relay admissions and the switch after rejoining' $rows
    }
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $rejectWanFile = Join-Path $OutputDirectory 'reject-next-wan'
    $script:relay = Start-Directory31
    Submit31 host
    $number = RoomNumber31
    if ($Case -eq 'RoomCodeWan') {
        Test-WanRoomCode31 $number
        return
    }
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
    $observerPaths = @(Log-28 observer 'GUEST_MEMBER_CONNECTED path=')
    Check-28 ($observerPaths.Count -eq 2 -and $observerPaths[0] -match 'path=Relay$' -and
        $observerPaths[1] -match 'path=Loopback upgrade=true$' -and
        @(DirectoryLog31 '^relay join requested$').Count -eq 1) 'The observer did not enter through one relay pair before switching to loopback.'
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
    $initialRoutes = $null
    if ($Case -eq 'RoomCodeRoutes') {
        $initialRoutes = @(Until {
            $rows = @(MemberRoutes31)
            if ($rows.Count -ge 3) { $rows }
        } 'both relay admissions and the loopback switch')
        $observerMember = ($initialRoutes | Where-Object route -eq 'loopback').member
        $observerRoutes = @($initialRoutes | Where-Object member -eq $observerMember | Sort-Object host_tick)
        Check-28 ($initialRoutes.Count -eq 3 -and @($initialRoutes.room | Sort-Object -Unique).Count -eq 1 -and
            @($initialRoutes.member | Sort-Object -Unique).Count -eq 2 -and
            ($observerRoutes.route -join ',') -ceq 'relay,loopback') 'Both initial relay routes and the observer switch must be recorded in the same room.'
    }
    Record-28 'Room code admits one loopback guest and one relay guest using the normal UI' @{
        directPeerSocket=$true; relayGuestSocket=$true; lookupUsesNoOffer=$true; members=3
    }
    if ($Case -in 'RoomCodeRoutes','RoomCodeRouteCompatibility') {
        Test-RouteReconnect31 $number $initialRoutes
        return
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
    $null = Until { Log-28 guest 'GUEST_MEMBER_RESUMED path=Relay' } 'the fallback guest resumes the same membership on the relay'
    $null = Until { Log-28 guest 'GUEST_UPGRADE_STABLE path=Loopback' } 'the fallback guest verifies its loopback connection'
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

function Test-WanRoomCode31([string]$Number) {
    $null = New-Item -ItemType File -Path $omitFile
    Submit31 guest $Number
    $null = Widget-28 guest ExitRoom
    $null = Until { Log-28 guest 'GUEST_UPGRADE_STABLE path=Wan' } 'guest verifies two-way room traffic over the UDP data channel' 45
    $null = Until { Log-28 host 'HOST_MEMBER_PATH path=Wan .*upgrade=true' } 'host switches the admitted guest to WAN'
    $wanReport = @(Until { DirectoryLog31 '^MEMBER_ROUTE .*route=wan$' } 'directory records WAN admission')[-1]
    $wanMember = [regex]::Match($wanReport, 'member=([0-9a-f]{32})').Groups[1].Value
    Check-28 ($wanMember.Length -eq 32) 'The WAN report lacks the member alias.'
    Wait-MemberPath31 host guest '公网直连'
    Check-28 (!(HasDirectorySocket31 guest)) 'The WAN guest still owns a TLS connection to the directory.'
    Check-28 (!(HasHostLoopbackSocket31 guest)) 'The WAN guest owns a local room TCP socket.'
    $paths = @(Log-28 guest 'GUEST_MEMBER_CONNECTED path=')
    Check-28 ($paths.Count -eq 2 -and $paths[0] -match 'path=Relay$' -and $paths[1] -match 'path=Wan upgrade=true$' -and
        @(DirectoryLog31 '^relay join requested$').Count -eq 1) 'The WAN guest did not start through exactly one relay pair.'
    FillCurrent30 guest 1 'Series B - E02.mp4'
    Seek30 host 11
    $hostSeek = AssertRoomPosition30 guest 11
    Permission30 $true
    Seek30 guest 14
    $guestSeek = AssertRoomPosition30 host 14
    Record-28 'The real room protocol and VLC decoders used the selected UDP data channel in both directions' @{
        hostAppliedGuestSeek=$guestSeek; guestAppliedHostSeek=$hostSeek
    }
    if ($env:TP31_TEST_LEGACY_CLIENT) {
        Start-Preview28Role newcomer $env:TP31_TEST_LEGACY_CLIENT
        Submit31 newcomer $Number
        $null = Widget-28 newcomer ExitRoom
        Wait-MemberPath31 newcomer guest '云中转'
        FillCurrent30 newcomer 1 'Series B - E02.mp4'
        Seek30 host 15
        $legacyPosition = AssertRoomPosition30 newcomer 15
        Check-28 (!(Log-28 newcomer 'GUEST_CONNECTION_STOP')) 'The older room client rejected the legacy roster.'
        Record-28 'The released protocol 10 guest accepts the roster and follows playback while a WAN guest is present' @{
            legacyPosition=$legacyPosition; sha256=(Get-FileHash -LiteralPath $env:TP31_TEST_LEGACY_CLIENT).Hash
        }
        Exit30 newcomer
        $null = Until { Log-28 host 'HOST_LEFT ' } 'the legacy guest leaves'
        Exit30 host
        $null = Until { Log-28 guest 'GUEST_ROOM_ENDED' } 'WAN guest receives closure after the legacy test' 18
        return
    }

    $null = New-Item -ItemType File -Path $omitFile
    [IO.File]::WriteAllText($rejectWanFile, 'always')
    Submit31 observer $Number
    $null = Widget-28 observer ExitRoom
    Wait-MemberPath31 host observer '云中转'
    Wait-MemberPath31 observer guest '公网直连'
    $null = Until { HasDirectorySocket31 observer } 'fallback observer owns a persistent relay socket'
    FillCurrent30 observer 1 'Series A - E03.mp4'
    Seek30 host 17
    $fallback = AssertRoomPosition30 observer 17
    $direct = AssertRoomPosition30 guest 17
    $null = Until { Log-28 observer 'GUEST_UPGRADE_ROUND_FAILED round=2$' } 'observer completes its two failed upgrade rounds' 45
    Check-28 (@(DirectoryLog31 '^wan offer rejected by local fixture$').Count -eq 2) 'WAN signaling did not follow the two-round budget.'
    Check-28 ((RoomNumber31 -OpenPanel) -ceq $Number) 'Room code changed during fallback.'
    Record-28 'The same room remained playable over WAN and ECS after two controlled signaling failures' @{
        wanPosition=$direct; relayPosition=$fallback; codeUnchanged=$true
    }

    foreach ($role in 'host','guest','observer') { Mute30 $role }
    RoomAction30 host TogglePlay
    $null = Until { Log-28 guest 'GUEST_PLAYBACK .*playing=True' } 'WAN guest is playing'
    Wake-29 guest
    $before = Position guest
    $ready = @(Log-28 guest 'WAN_WEBVIEW_READY browser_pid=\d+')[-1]
    $browserId = [int]([regex]::Match($ready, 'browser_pid=(\d+)').Groups[1].Value)
    $browser = Get-CimInstance Win32_Process -Filter "ProcessId=$browserId"
    $isolatedProfile = Join-Path $OutputDirectory 'profiles\guest\webview.wan'
    Check-28 ($browser -and $browser.Name -eq 'msedgewebview2.exe' -and
        $browser.CommandLine.IndexOf($isolatedProfile, [StringComparison]::OrdinalIgnoreCase) -ge 0) 'The test browser does not own the WAN guest profile.'
    $handle = Get-Process -Id $browserId
    $handle.Kill()
    Check-28 ($handle.WaitForExit(5000)) 'The assigned WAN guest browser did not stop.'
    $null = Until { Log-28 guest 'GUEST_MEMBER_RECONNECTING' } 'WAN guest notices the broken direct stream' 18
    Wake-29 guest
    $offline = Position guest
    Check-28 ($offline -ge $before) 'The WAN guest rolled back when the transport broke.'
    RoomAction30 host TogglePlay
    $null = Until { Log-28 host 'HOST_PLAYBACK host Pause .*playing=False' } 'host pauses while the guest reconnects'
    Seek30 host 23
    $null = Until { Log-28 guest 'GUEST_MEMBER_RESUMED path=Relay' } 'the former WAN guest resumes through relay' 28
    $null = Until { Log-28 host 'HOST_(REATTACH|REPLACE) relay' } 'the host keeps the same admitted member'
    Check-28 (@(Log-28 guest 'GUEST_UPGRADE_ROUND round=').Count -eq 1) 'Automatic resume restarted attempts after stable direct.'
    Wait-MemberPath31 host guest '云中转'
    $null = Until { DirectoryLog31 "^MEMBER_ROUTE .*member=$wanMember .*route=relay$" } 'the ECS route log preserves the member alias'
    ExpectSlots-28 guest @('Series B - E02.mp4','_','_','_')
    Check-28 (@(Log-28 guest 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) 'Resuming the WAN guest reimported the host table.'
    $resumePosition = AssertRoomPosition30 guest 23
    $relayObserver = AssertRoomPosition30 observer 23
    Record-28 'The WAN guest kept playing offline and resumed its membership and latest paused position over ECS' @{
        before=$before; offline=$offline; resumedPosition=$resumePosition; otherGuestPosition=$relayObserver; importedOnce=$true
    }

    Exit30 host
    foreach ($role in 'guest','observer') {
        $null = Until { Log-28 $role 'GUEST_ROOM_ENDED' } "$role receives room closure" 18
    }
}
