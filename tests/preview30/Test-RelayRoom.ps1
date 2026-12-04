. (Join-Path $PSScriptRoot '../preview29/Test-PlayerTools.ps1')

function Wake-29([string]$Role) {
    $main = Until { WindowFor $Role } "$Role player window"
    $overlay = Until { ChromeFor $Role } "$Role playback controls"
    if (Present $Role ShowEpisodes) { return }
    $target = [IntPtr]$overlay.Current.NativeWindowHandle
    Post-29 $Role $target 0x0204 2 ((300 -shl 16) -bor 220)
    Post-29 $Role $target 0x0205 0 ((300 -shl 16) -bor 220)
    if (!(Present $Role ShowEpisodes)) {
        $target = [IntPtr]$main.Current.NativeWindowHandle
        Post-29 $Role $target 0x0100 9 0x000F0001
        Post-29 $Role $target 0x0101 9 ([int]0xC00F0001)
    }
    $null = Widget-28 $Role ShowEpisodes
}

function Start-LocalRelay30([string]$ServerPath = (Join-Path $PSScriptRoot '../../relay/server.py'), [string]$ServerArguments = '') {
    $server = (Resolve-Path -LiteralPath $ServerPath).Path
    $arguments = '"{0}" --bind 127.0.0.1 --port {1} --cert "{2}" --key "{3}"' -f $server,$env:TWINPLAY_RELAY_PORT,$env:TP30_TEST_CERT,$env:TP30_TEST_KEY
    $log = Join-Path $OutputDirectory "relay-$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())"
    $options = @{
        FilePath=$env:TP30_TEST_PYTHON; ArgumentList="$arguments $ServerArguments"; WindowStyle='Hidden'; PassThru=$true
        RedirectStandardError="$log.stderr"; RedirectStandardOutput="$log.stdout"
    }
    $relay = Start-Process @options
    [ordered]@{
        id=$relay.Id; path=$relay.Path; startTicks=$relay.StartTime.ToUniversalTime().Ticks.ToString()
    } | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $OutputDirectory 'relay-process.json')
    $null = Until {
        if ($relay.HasExited) { throw "Isolated relay exited with code $($relay.ExitCode)." }
        $tcp = [Net.Sockets.TcpClient]::new()
        try { $tcp.Connect('127.0.0.1', [int]$env:TWINPLAY_RELAY_PORT); $true }
        catch [Net.Sockets.SocketException] { $false }
        finally { $tcp.Dispose() }
    } 'isolated TLS listener ready' 8
    $relay
}

function Initialize-Preview28Scenario {
    $hostSlots = if ($Case -eq 'RelayBilibili') {
        ,@([ordered]@{ Bvid='BV1Kb411W75N'; Part=2; Cid=0; EpisodeId=0; SeasonId=0 })
    } else {
        ,@((LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E01.mp4')),
            $null, (LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E03.mp4')), $null)
    }
    Set-FixtureProfile28 host $hostSlots
    foreach ($role in $Roles | Where-Object { $_ -ne 'host' }) {
        Set-FixtureProfile28 $role @($null,$null,$null,$null,$null,$null,$null,$null)
    }
}

function RoomAction30([string]$Role, [string]$Id) {
    if (!(Present $Role $Id)) { Wake-29 $Role }
    ClickWidget $Role $Id
}

function Select-HostTransport30 {
    $id = if ($Network -eq 'Relay') { 'RelayTransportMode' } else { 'RadminTransportMode' }
    (Widget-28 host $id).GetCurrentPattern($selection).Select()
}

function Join30([string]$Role, [string]$Invitation) {
    Open-29 $Role ShowMembers Submit
    $hosting = $Role -eq 'host'
    $mode = if ($hosting) { 'HostMode' } else { 'JoinMode' }
    (Widget-28 $Role $mode).GetCurrentPattern($selection).Select()
    (Widget-28 $Role Nickname).GetCurrentPattern($value).SetValue("QA-$Role")
    if ($hosting) {
        Select-HostTransport30
    } else {
        (Widget-28 $Role HostAddress).GetCurrentPattern($value).SetValue($Invitation)
    }
    RoomAction30 $Role Submit
    $null = Widget-28 $Role ExitRoom
}

function Exit30([string]$Role) {
    Open-29 $Role ShowMembers ExitRoom
    RoomAction30 $Role ExitRoom
    $confirm = Until { OwnedElement-28 $Role ConfirmRoomExit } "$Role confirms exit"
    $confirm.GetCurrentPattern($invoke).Invoke()
}

function Seek30([string]$Role, [double]$Seconds) {
    Wake-29 $Role
    $slider = Until {
        $element = Present $Role SeekVideo
        if ($element -and $element.Current.IsEnabled -and $element.GetCurrentPattern($range).Current.Maximum -gt $Seconds) {
            $element
        }
    } "$Role active decoded seek"
    $slider.GetCurrentPattern($range).SetValue($Seconds)
}

function Permission30([bool]$Allow, [switch]$Disconnected, [string]$Member = 'guest', [switch]$SkipGuestWindow) {
    $peer = if ($Disconnected) { 'reconnecting' } else { '.+' }
    $before = @(Log-28 host "HOST_PERMISSION peer=$peer allowed=$Allow").Count
    Open-29 host ShowMembers ExitRoom
    $byId = [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, 'MemberMore')
    $button = Until {
        $chrome = ChromeFor host
        if ($chrome) {
            $chrome.FindAll($desc, $byId) |
                Where-Object { (Visible $_) -and $_.Current.Name -like "*QA-$Member" } | Select-Object -First 1
        }
    } "$Member member menu"
    $button.GetCurrentPattern($invoke).Invoke()
    $permission = Until { OwnedElement-28 host MemberPermission } 'permission menu item'
    $permission.GetCurrentPattern($invoke).Invoke()
    $null = Until { @(Log-28 host "HOST_PERMISSION peer=$peer allowed=$Allow").Count -gt $before } 'host permission committed'
    if ($Disconnected -or $SkipGuestWindow) { return }
    $null = Until {
        Wake-29 $Member
        if ((Widget-28 $Member TogglePlay).Current.IsEnabled -eq $Allow) { $true }
    } "$Member control follows current permission"
}

function FillCurrent30([string]$Role, [int]$Slot, [string]$Filename) {
    CloseSidebar-28 $Role
    RoomAction30 $Role ChooseMissingVideo
    NativeDialog-29 $Role "为第 $Slot 集选择本地视频" (Join-Path $FixtureDirectory $Filename)
    $null = Until { Log-28 $Role "PLAYER_OPENED slot=$Slot " } "$Role decoded local slot $Slot" 25
    Open-29 $Role ShowMembers ExitRoom
}

function AssertRoomPosition30([string]$Role, [double]$Target) {
    $position = Until {
        Wake-29 $Role
        $position = Position $Role
        if ([Math]::Abs($position - $Target) -lt .85) { $position }
    } "$Role player at $Target seconds"
    [Math]::Round($position, 3)
}

function Mute30([string]$Role) {
    RoomAction30 $Role AudioOptions
    (Widget-28 $Role AudioVolume).GetCurrentPattern($range).SetValue(0)
}

function Test-Preview28Scenario {
    if ($Case -in 'RelayLocal','RelayBilibili') {
        $script:relay = Start-LocalRelay30
    }
    Join30 host
    $route = if ($Network -eq 'Relay') {
        Check-28 ((Widget-28 host CopyAddress).Current.IsEnabled) 'Copy invite action is disabled.'
        $invitation = (Widget-28 host RoomAddress).GetCurrentPattern($value).Current.Value
        Check-28 ($invitation -match '^TPR1\.[A-Za-z0-9_.-]+$') 'Host UI did not show a valid invite shape.'
        $invitation
    } else { $session.address }
    foreach ($role in $Roles | Where-Object { $_ -ne 'host' }) { Join30 $role $route }
    $members = $Roles.Count
    $null = Until { Log-28 host "HOST_ROSTER members=$members\b" } "host sees $members members"
    foreach ($role in $Roles | Where-Object { $_ -ne 'host' }) {
        if ($Case -eq 'RelayBilibili') {
            ExpectSlots-28 $role @('BV1Kb411W75N/2')
            $null = Until { Log-28 $role 'BILI_PLAYER_OPENED slot=1 .*p=2 .*frame=[1-9]' } "$role anonymous Bilibili decoder" 75
        } else {
            ExpectSlots-28 $role @('_','_','_','_')
        }
        Check-28 (@(Log-28 $role 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) "$role must apply the first join table once."
    }
    Record-28 'Opened through the normal room UI and applied the host table once' @{
        route=$Network; members=$members; copyActionAvailable=($Network -eq 'Relay')
    }
    if ($Network -eq 'Relay') {
        $expected = @([Net.Dns]::GetHostAddresses($env:TWINPLAY_RELAY_HOST) | ForEach-Object IPAddressToString)
        foreach ($role in $Roles) {
            $owner = (ProcessFor $role).Id
            $connections = @(Get-NetTCPConnection -OwningProcess $owner -State Established -ErrorAction SilentlyContinue |
                Where-Object { $_.RemoteAddress -in $expected -and $_.RemotePort -eq [int]$env:TWINPLAY_RELAY_PORT })
            Check-28 ($connections.Count -gt 0) "$role has no established outgoing relay socket."
        }
        Record-28 'Each assigned TwinPlay process owns an outgoing connection to the configured TLS relay'
    }

    if ($Case -eq 'RelayBilibili') {
        $hostSample = @(Until { Log-28 host 'BILI_PLAYER_OPENED slot=1 .*p=2 .*frame=[1-9]' } 'host anonymous Bilibili decoder' 75)[-1]
        Seek30 host 9
        $guestSample = @(Until { Log-28 guest 'BILI_PLAYER_APPLIED slot=1 .*target=9\.000 .*playing=False' } 'guest applied the anonymous Bilibili room seek' 25)[-1]
        Record-28 'Anonymous Bilibili decoded in both processes and followed a paused seek' @{
            host=$hostSample; guest=$guestSample
        }
    } else {
        FillCurrent30 guest 1 'Series B - E02.mp4'
        if ('observer' -in $Roles) { FillCurrent30 observer 1 'Series A - E03.mp4' }
        Seek30 host 11
        $guestPosition = AssertRoomPosition30 guest 11
        $observerPosition = if ('observer' -in $Roles) { AssertRoomPosition30 observer 11 }
        Record-28 'Each local decoder follows the host seek with its own file' @{
            host=(AssertRoomPosition30 host 11); guest=$guestPosition; observer=$observerPosition
        }
    }

    if ($Case -eq 'RelayLocal') {
        foreach ($role in $Roles) { Mute30 $role }
        Permission30 $true
        Seek30 guest 14
        $null = AssertRoomPosition30 host 14
        RoomAction30 host TogglePlay
        $null = Until { Log-28 guest 'GUEST_PLAYBACK .*playing=True .*slot=1 ' } 'guest starts playing'
        Wake-29 guest
        $before = Position guest
        $guestSyncBefore = @(Log-28 guest 'GUEST_SYNC ').Count
        $script:relay.Kill()
        Check-28 ($script:relay.WaitForExit(5000)) 'Failed to stop only the isolated relay.'
        $null = Until { Log-28 guest 'GUEST_RELAY_RECONNECTING' } 'guest enters reconnect state'
        Start-Sleep -Seconds 2
        Wake-29 guest
        $whileDisconnected = Position guest
        Check-28 ($whileDisconnected -gt ($before + 1)) 'Decoder stopped advancing while relay was disconnected.'
        Check-28 (@(Log-28 guest 'GUEST_SYNC ').Count -eq $guestSyncBefore) 'Guest received a heartbeat while relay was stopped.'
        Permission30 $false -Disconnected
        RoomAction30 host NextEpisode
        $null = Until { Log-28 host 'HOST_PLAYBACK .*NextEpisode .*slot=3 ' } 'host switches to slot 3 while offline'
        $null = Until { Log-28 host 'PLAYER_OPENED slot=3 ' } 'host locally decodes slot 3 before pausing'
        RoomAction30 host TogglePlay
        RoomAction30 host ShowMore
        RoomAction30 host PlaybackRate
        $rateChoice = [Windows.Automation.PropertyCondition]::new($uia::NameProperty, ('1.5' + [char]0x00D7))
        $rate = Until { (ChromeFor host).FindFirst($desc, $rateChoice) } '1.5x rate choice'
        $rate.GetCurrentPattern($invoke).Invoke()
        RoomAction30 host CloseMore
        Seek30 host 19
        $state = @(Until { Log-28 host 'HOST_PLAYBACK .*Seek .*playing=False position=19\.000 slot=3 .*rate=1\.5 ' } 'host latest offline room state')[-1]
        $script:relay = Start-LocalRelay30
        $null = Until { Log-28 guest 'GUEST_RELAY_RESUMED' } 'guest resumes its existing relay membership' 35
        $null = Until { Log-28 observer 'GUEST_RELAY_RESUMED' } 'observer resumes its existing relay membership' 35
        $null = Until { Log-28 guest 'GUEST_PLAYBACK .*playing=False position=19\.000 slot=3 .*rate=1\.5 ' } 'guest restores latest state' 35
        $null = Until { Log-28 observer 'GUEST_PLAYBACK .*playing=False position=19\.000 slot=3 .*rate=1\.5 ' } 'observer restores latest state' 35
        ExpectSlots-28 guest @('Series B - E02.mp4','_','_','_')
        ExpectSlots-28 observer @('Series A - E03.mp4','_','_','_')
        foreach ($role in 'guest','observer') {
            Check-28 (@(Log-28 $role 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) "$role reapplied the table after reconnect."
        }
        FillCurrent30 guest 3 'Series B - E02.mp4'
        $afterRestore = AssertRoomPosition30 guest 19
        $rateApplied = @(Until { Log-28 guest 'VLC_PLAYER_RATE slot=3 requested=1\.5 actual=1\.5' } 'guest decoder rate applied' 15)[-1]
        Check-28 (!(Widget-28 guest TogglePlay).Current.IsEnabled) 'Revoked guest control returned after reconnect.'
        Open-29 host ShowMembers ExitRoom
        Check-28 ((Widget-28 host RoomAddress).GetCurrentPattern($value).Current.Value -eq $route) 'Host invitation changed across relay restart.'
        Record-28 'Relay outage kept local playback moving and restored the same room and guest fills' @{
            positionBefore=$before; positionOffline=$whileDisconnected; hostState=$state
            guestPositionAfterFill=$afterRestore; guestDecoderRate=$rateApplied; guestControl=$false; invitationUnchanged=$true
        }
        Permission30 $true
        Seek30 guest 23
        $null = AssertRoomPosition30 host 23
        Record-28 'Recovered member can control playback after a fresh grant'
    }
    Exit30 host
    foreach ($role in $Roles | Where-Object { $_ -ne 'host' }) {
        $null = Until { Log-28 $role 'GUEST_ROOM_ENDED' } "$role receives explicit room closure" 15
    }
    Record-28 'Host closes the room through confirmation and each guest receives explicit closure'
}
