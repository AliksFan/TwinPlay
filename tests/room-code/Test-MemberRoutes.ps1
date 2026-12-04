. (Join-Path $PSScriptRoot 'Test-RoomCode.ps1')

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $fault = Join-Path $OutputDirectory 'first-route-report'
    $terminal = $env:TP31_MEMBER_ROUTE_FAULT -eq 'terminal'
    $radmin = '127.0.0.1'
    $script:relay = Start-Directory31
    Submit31 host
    $number = RoomNumber31

    $null = New-Item -ItemType File -Path $omitFile
    Submit31 guest $number
    $null = Widget-28 guest ExitRoom
    $relayPort = [int]$env:TWINPLAY_RELAY_PORT
    $relaySocket = Until {
        $sockets = @(Connections31 guest | Where-Object RemotePort -eq $relayPort)
        if ($sockets.Count -eq 1) { $sockets[0].LocalPort }
    } 'the relay-only guest owns its original ECS transport'
    Wait-MemberPath31 host guest '云中转'
    FillCurrent30 guest 1 'Series B - E02.mp4'

    if ($Case -ne 'MemberRoutesLegacyRelay' -and !$terminal) {
        Set-Content -LiteralPath $fault -Value $env:TP31_MEMBER_ROUTE_FAULT -Encoding Ascii
    }
    Submit31 observer $number
    $null = Widget-28 observer ExitRoom
    $null = Until { Log-28 observer 'GUEST_UPGRADE_STABLE path=Radmin' } 'the upgraded guest verifies a business round trip over Radmin' 30
    $null = Until { HasHostDirectSocket31 observer $radmin } 'host and guest own opposite ends of the simulated Radmin TCP connection'
    if ($Case -ne 'MemberRoutesLegacyRelay' -and !$terminal) {
        $expectedFault = if ($env:TP31_MEMBER_ROUTE_FAULT -eq 'lose-ack') {
            '^first direct route ACK lost after local commit$'
        } else {
            '^first direct route report rejected by local fixture$'
        }
        $null = Until { DirectoryLog31 $expectedFault } 'the local directory injects the first-report fault'
        Check-28 (@(DirectoryLog31 $expectedFault).Count -eq 1) 'The fixture injected more than one report fault.'
    }
    Wait-MemberPath31 host observer 'Radmin'
    FillCurrent30 observer 1 'Series A - E03.mp4'
    Permission30 $true -Member observer
    Seek30 observer 11
    $positions = @{}
    foreach ($role in 'host','guest','observer') { $positions[$role] = AssertRoomPosition30 $role 11 }
    Check-28 (!(Log-28 observer 'GUEST_MEMBER_RECONNECTING|GUEST_MEMBER_RESUMED')) 'Reporting interrupted the Radmin room stream.'
    $pathLog = @(Log-28 observer 'GUEST_MEMBER_CONNECTED path=')
    Check-28 ($pathLog.Count -eq 2 -and $pathLog[0] -match 'path=Relay$' -and
        $pathLog[1] -match 'path=Radmin upgrade=true$') 'Expected formal ECS admission followed by the Radmin handoff.'
    Record-28 'ECS first, verified Radmin TCP and playback control from the upgraded guest' @{
        paths=$pathLog; positions=$positions; directSocket=@(Connections31 observer |
            Where-Object { $_.LocalAddress -eq $radmin -and $_.RemoteAddress -eq $radmin -and $_.RemotePort -ne $relayPort } |
            Select-Object LocalAddress,LocalPort,RemoteAddress,RemotePort)
    }

    $null = Until { Log-28 guest 'GUEST_UPGRADE_ROUND_FAILED round=2$' } 'two failed attempts with the ECS stream still active' 55
    RoomAction30 host TogglePlay
    $null = Until { Log-28 guest 'GUEST_PLAYBACK .*playing=True' } 'ECS guest follows play'
    Start-Sleep -Seconds 3
    $playbackCount = @(Log-28 guest 'GUEST_PLAYBACK ').Count
    RoomAction30 host TogglePlay
    $null = Until {
        $states = @(Log-28 guest 'GUEST_PLAYBACK ')
        if ($states.Count -gt $playbackCount -and $states[-1] -match 'playing=False') { $states[-1] }
    } 'ECS guest follows pause'
    Check-28 (@(Connections31 guest | Where-Object { $_.RemotePort -eq $relayPort -and $_.LocalPort -eq $relaySocket }).Count -eq 1) 'Failed probes replaced the ECS connection.'
    Check-28 (@(Log-28 guest 'GUEST_UPGRADE_ROUND round=').Count -eq 2) 'ECS guest exceeded the two-round budget.'
    Check-28 (@(Log-28 observer 'GUEST_UPGRADE_ROUND round=').Count -eq 1) 'The successful guest probed again after reporting failed.'
    Record-28 'The relay-only guest follows play and pause on its original TCP connection after two failed attempts' @{
        relaySocket=$relaySocket; attempts=@(Log-28 guest 'GUEST_UPGRADE_ROUND round=')
    }

    $routes = @(MemberRoutes31)
    if ($terminal) {
        $directStop = @(Log-28 observer 'GUEST_ROUTE_REPORT_TERMINAL path=Radmin attempt=1 reason=RouteConflict$')
        $ecsStop = @(Log-28 guest 'GUEST_ROUTE_REPORT_TERMINAL outcome=RelayAttemptsExhausted attempt=1 reason=Ended$')
        Check-28 ($directStop.Count -eq 1 -and $ecsStop.Count -eq 1) 'The two terminal replies must retire their individual events.'
        Check-28 (@(DirectoryLog31 '^FIXTURE_REPORT_CONFLICT$').Count -eq 1 -and
            @(DirectoryLog31 '^FIXTURE_REPORT_ENDED$').Count -eq 1) 'A terminal reply was retried.'
        foreach ($role in 'guest','observer') {
            Check-28 (!(Log-28 $role 'GUEST_ROUTE_REPORT_RETRY|GUEST_ROUTE_REPORT_CONFIRMED|GUEST_ROUTE_REPORT_LEGACY_ACK')) 'A terminal reply was treated as transient or successful.'
        }
        $persisted = @(PersistedMemberRoutes31 'member-routes')
        Check-28 ($persisted.Count -eq 2 -and
            @($persisted | Where-Object { $_.route -ne 'relay' -or $_.attempts -ne 0 }).Count -eq 0) 'The fixture unexpectedly persisted a rejected report.'
        Record-28 'Terminal report rejections end reporting without disturbing either playback stream' @{
            logs=@($directStop + $ecsStop); routes=$persisted
        }
    } elseif ($Case -eq 'MemberRoutesBaseline') {
        Check-28 ($routes.Count -eq 2 -and @($routes | Where-Object route -ne 'relay').Count -eq 0) 'The baseline did not reproduce the missing Radmin route.'
        Record-28 'Baseline reproduces one lost direct report despite Radmin playback' $routes
    } else {
        $outcome = '已尝试 2 次，继续使用 ECS'
        foreach ($viewer in 'host','guest','observer') {
            Wait-MemberPath31 $viewer guest '云中转'
            Wait-MemberPath31 $viewer observer 'Radmin'
            $null = Until { (MemberRouteText31 $viewer guest 'MemberRouteOutcome') -ceq $outcome } "$viewer sees the ECS outcome"
            Check-28 ((MemberRouteText31 $viewer guest 'MemberRouteLabel') -ceq '最近确认线路') "$viewer cannot read the line label."
            Check-28 (!(MemberRouteText31 $viewer observer 'MemberRouteOutcome')) "$viewer incorrectly shows the ECS outcome for the Radmin member."
        }
        $routes = @(Until {
            $rows = @(MemberRoutes31)
            if ($rows.Count -ge 3) { $rows }
        } 'the direct-route retry is recorded')
        $upgraded = @($routes | Group-Object member | Where-Object Count -eq 2)
        Check-28 ($routes.Count -eq 3 -and $upgraded.Count -eq 1 -and
            ((@($upgraded[0].Group | Sort-Object host_tick).route -join ',') -ceq 'relay,radmin')) 'Expected exactly one relay and Radmin entry for one member, and only one relay for the other.'
        if ($Case -eq 'MemberRoutesLegacyRelay') {
            $null = Until { Log-28 observer 'GUEST_ROUTE_REPORT_LEGACY_ACK path=Radmin$' } 'old relay accepts the compatible direct route request'
            Check-28 (!(Log-28 observer 'GUEST_ROUTE_REPORT_CONFIRMED')) 'A legacy ACK was treated as durable.'
            Record-28 'Legacy relay returns the compatible ACK and current peers show the live outcome' $routes
        } else {
            $retry = @(Log-28 observer 'GUEST_ROUTE_REPORT_RETRY path=Radmin attempt=1 ')
            $ack = @(Log-28 observer 'GUEST_ROUTE_REPORT_CONFIRMED path=Radmin attempt=2$')
            Check-28 ($retry.Count -eq 1 -and $ack.Count -eq 1) 'One report retry and one durable confirmation were expected.'
            $null = Until { Log-28 guest 'GUEST_ROUTE_REPORT_CONFIRMED outcome=RelayAttemptsExhausted' } 'ECS outcome has a durable ACK'
            $persisted = @(PersistedMemberRoutes31 'member-routes')
            $byMember = @($persisted | Group-Object member)
            $direct = @($byMember | Where-Object Count -eq 2)
            $stayed = @($byMember | Where-Object Count -eq 1)
            Check-28 ($persisted.Count -eq 3 -and $direct.Count -eq 1 -and $stayed.Count -eq 1) 'Unexpected persisted member history shape.'
            Check-28 (($direct[0].Group.route -join ',') -ceq 'relay,radmin' -and
                $direct[0].Group[0].host_tick -lt $direct[0].Group[1].host_tick -and
                !$direct[0].Group[0].latest -and $direct[0].Group[1].latest -and $direct[0].Group[1].attempts -eq 0) 'Wrong latest route for the upgraded member.'
            Check-28 ($stayed[0].Group[0].route -ceq 'relay' -and $stayed[0].Group[0].attempts -eq 2 -and
                $stayed[0].Group[0].latest) 'Two failed attempts must annotate the original service-observed ECS row.'
            Record-28 'Playback, member panels and durable route history agree after the retry' @{
                reportRetry=$retry; durableAck=$ack; routes=$persisted; viewers=@('host','guest','observer')
            }
        }
    }

    Exit30 host
    foreach ($role in 'guest','observer') {
        $null = Until { Log-28 $role 'GUEST_ROOM_ENDED' } "$role receives the room-ended message" 18
    }
}
