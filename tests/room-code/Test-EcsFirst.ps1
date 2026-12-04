. (Join-Path $PSScriptRoot 'Test-RoomCode.ps1')

function RelaySocketKey([string]$Role) {
    @(Connections31 $Role | Where-Object RemotePort -eq ([int]$env:TWINPLAY_RELAY_PORT) |
        ForEach-Object { "$($_.LocalAddress):$($_.LocalPort)>$($_.RemoteAddress):$($_.RemotePort)" })
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    Submit31 host
    $number = RoomNumber31

    # The directory returns a relay invitation but no direct endpoint for this one lookup.
    $null = New-Item -ItemType File -Path $omitFile
    Submit31 guest $number
    $null = Widget-28 guest ExitRoom
    $relaySocket = @(Until {
        $keys = @(RelaySocketKey guest)
        if ($keys.Count -eq 1) { $keys }
    } 'the room owns one established relay socket')
    Wait-MemberPath31 host guest '云中转'
    FillCurrent30 guest 1 'Series B - E02.mp4'

    Submit31 observer $number
    $null = Widget-28 observer ExitRoom
    $null = Until { Log-28 observer 'GUEST_UPGRADE_STABLE path=Loopback' } 'the second guest verifies a two-way loopback room stream'
    $null = Until { HasHostLoopbackSocket31 observer } 'the upgraded guest owns a paired loopback socket'
    $null = Until { !(HasDirectorySocket31 observer) } 'the upgraded guest releases the relay socket'
    Wait-MemberPath31 host observer '同机'
    Wait-MemberPath31 host guest '云中转'
    $observerLog = @(Log-28 observer 'GUEST_MEMBER_CONNECTED path=')
    Check-28 ($observerLog.Count -eq 2 -and $observerLog[0] -match 'path=Relay$' -and
        $observerLog[1] -match 'path=Loopback upgrade=true$') 'The first business connection was not relay, or the guest opened another connection.'
    Check-28 (!(Log-28 observer 'GUEST_MEMBER_RECONNECTING|GUEST_MEMBER_RESUMED')) 'A live upgrade used the reconnect flow.'
    Check-28 (@(Log-28 observer 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) 'Upgrade reapplied the host playlist.'
    FillCurrent30 observer 1 'Series A - E03.mp4'
    Permission30 $true -Member observer
    Seek30 observer 11
    $positions = @{}
    foreach ($role in 'host','guest','observer') { $positions[$role] = AssertRoomPosition30 $role 11 }
    Record-28 'Both clients start via relay, and the upgraded client can seek all decoders' @{
        upgraded=$observerLog; positions=$positions; relaySocket=$relaySocket
    }

    $null = Until { Log-28 guest 'GUEST_UPGRADE_ROUND_FAILED round=2$' } 'the first guest exhausts its two rounds' 55
    RoomAction30 host TogglePlay
    $null = Until { Log-28 guest 'GUEST_PLAYBACK .*playing=True' } 'the guest plays via the original relay'
    Start-Sleep -Seconds 6
    $playbackCount = @(Log-28 guest 'GUEST_PLAYBACK ').Count
    RoomAction30 host TogglePlay
    $null = Until {
        $states = @(Log-28 guest 'GUEST_PLAYBACK ')
        if ($states.Count -gt $playbackCount -and $states[-1] -match 'playing=False') { $states[-1] }
    } 'the guest follows the paused position over relay'
    Check-28 ((@(RelaySocketKey guest) -join ',') -ceq ($relaySocket -join ',')) 'The two failed rounds replaced the relay socket.'
    Check-28 (@(Log-28 guest 'GUEST_UPGRADE_ROUND round=').Count -eq 2) 'The guest used a different number of rounds.'
    Check-28 (@(Log-28 guest 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) 'The guest reapplied the playlist.'
    Check-28 (@(Log-28 host 'HOST_JOIN relay$').Count -eq 2 -and
        !(Log-28 host 'HOST_REPLACE|HOST_REATTACH|HOST_MEMBER_RECONNECTING')) 'A route attempt changed host membership.'
    if (!$env:TP31_TEST_DIRECTORY_SERVER) {
        $routes = @(Until {
            $rows = @(MemberRoutes31)
            if ($rows.Count -ge 3) { $rows }
        } 'one relay route per member and one later direct route')
        $upgraded = @($routes | Group-Object member | Where-Object Count -eq 2)
        Check-28 ($routes.Count -eq 3 -and $upgraded.Count -eq 1 -and
            ((@($upgraded[0].Group | Sort-Object host_tick).route -join ',') -ceq 'relay,loopback')) 'Route records disagree with the actual guest streams.'
        Record-28 'The relay records the same member alias in host-tick order' $routes
    }
    Record-28 'Two failed rounds leave the same relay socket serving play and pause' @{
        socket=$relaySocket; attempts=@(Log-28 guest 'GUEST_UPGRADE_ROUND round=')
    }

    Exit30 host
    foreach ($role in 'guest','observer') {
        $null = Until { Log-28 $role 'GUEST_ROOM_ENDED' } "$role receives the room-ended message" 18
    }
}
