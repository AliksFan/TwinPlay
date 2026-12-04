. (Join-Path $PSScriptRoot 'Test-RoomCode.ps1')

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $mode = $env:TP31_PROBE_BOUNDARY
    $fallback = $mode -eq 'direct-fallback'
    $script:relay = Start-Directory31
    Submit31 host
    $number = RoomNumber31
    Submit31 guest $number
    if ($fallback) {
        $null = Until { Log-28 guest 'GUEST_UPGRADE_STABLE path=Radmin$' } 'second round confirmed a direct business stream' 30
        Wait-MemberPath31 host guest 'Radmin'
        $null = Until { Log-28 guest 'GUEST_ROUTE_REPORT_CONFIRMED path=Radmin' } 'the successful route is in SQLite'
        $null = New-Item -ItemType File -Path (Join-Path $OutputDirectory 'drop-confirmed-direct')
        $null = Until { DirectoryLog31 '^FIXTURE_CONFIRMED_DIRECT_DISCONNECTED$' } 'the fixture ends the confirmed direct TCP stream'
    } else {
        $round = if ($mode -eq 'cancel-first') { 1 } else { 2 }
        $null = Until { DirectoryLog31 "^FIXTURE_ECS_DISCONNECTED_DURING_DIRECT_PROBE round=$round$" } 'the fixture ends ECS while the direct attempt is active'
    }
    $null = Until { Log-28 guest 'GUEST_MEMBER_RESUMED path=Relay$' } 'the same guest resumes on ECS' 35
    $failedRound = if ($mode -eq 'cancel-first') { 2 } else { 1 }
    $null = Until { Log-28 guest "GUEST_UPGRADE_ROUND_FAILED round=$failedRound$" } 'exactly one round finishes unsuccessfully' 25
    Wait-MemberPath31 host guest '云中转'
    Wait-MemberPath31 guest guest '云中转'
    FillCurrent30 guest 1 'Series B - E02.mp4'
    Seek30 host 11
    $positions = @{ host=(AssertRoomPosition30 host 11); guest=(AssertRoomPosition30 guest 11) }
    $started = @(Log-28 guest 'GUEST_UPGRADE_ROUND round=')
    $failed = @(Log-28 guest 'GUEST_UPGRADE_ROUND_FAILED round=')
    Check-28 ($started.Count -eq 2 -and $failed.Count -eq 1) 'The interrupted or successful round changed the two-start budget or counted as a completed failure.'
    $expected = if ($fallback) { 'relay,radmin,relay' } else { 'relay,relay' }
    $null = Until { ((@(PersistedMemberRoutes31)).route -join ',') -ceq $expected } 'SQLite shows the original room routes followed by ECS recovery'
    $outcome = '已尝试 2 次，继续使用 ECS'
    $baseline = $Case -eq 'ProbeBoundaryBaseline'
    if ($baseline) {
        $null = Until { Log-28 guest 'GUEST_ROUTE_REPORT_CONFIRMED outcome=RelayAttemptsExhausted' } 'baseline prematurely persists the outcome'
    }
    $rows = @(PersistedMemberRoutes31 'resumed')
    Check-28 (@($rows | Group-Object room,member).Count -eq 1 -and $rows[-1].latest) 'Automatic recovery changed the member identity or the latest route.'
    foreach ($viewer in 'host','guest') {
        $display = MemberRouteText31 $viewer guest 'MemberRouteOutcome'
        if ($baseline) {
            Check-28 ($display -ceq $outcome) "$viewer does not reproduce the false two-attempt explanation."
        } else {
            Check-28 (!$display) "$viewer mislabels the one completed failure."
        }
    }
    if ($baseline) {
        Check-28 ($rows[-1].attempts -eq 2) 'The baseline did not reproduce the false durable flag.'
    } else {
        Check-28 (@($rows | Where-Object attempts -ne 0).Count -eq 0 -and
            !(Log-28 guest 'GUEST_ROUTE_REPORT_.*outcome=RelayAttemptsExhausted')) 'A false two-attempt result reached SQLite or the report queue.'
    }
    Record-28 'The guest resumes playback on ECS after two starts and only one completed failure' @{
        mode=$mode; baseline=$baseline; started=$started; failed=$failed; positions=$positions; routes=$rows
    }

    if (!$baseline -and $mode -eq 'cancel-first') {
        Exit30 guest
        $null = Until { Log-28 host 'HOST_LEFT relay$' } 'the host sees explicit leave'
        Submit31 guest $number
        $null = Until { @(Log-28 guest 'GUEST_UPGRADE_ROUND round=1$').Count -eq 2 } 'explicit rejoin gets a fresh round one'
        $null = Until { @(Log-28 guest 'GUEST_UPGRADE_ROUND_FAILED round=2$').Count -eq 2 } 'both fresh rounds run to completion' 30
        $null = Until { Log-28 guest 'GUEST_ROUTE_REPORT_CONFIRMED outcome=RelayAttemptsExhausted' } 'the genuine two-round outcome is durable'
        foreach ($viewer in 'host','guest') {
            $null = Until { (MemberRouteText31 $viewer guest 'MemberRouteOutcome') -ceq $outcome } "$viewer sees the genuine two-round outcome"
        }
        $after = @(PersistedMemberRoutes31 'rejoined')
        $members = @($after | Group-Object member)
        $new = @($members | Where-Object Count -eq 1)
        $old = @($members | Where-Object Count -eq 2)
        Check-28 ($after.Count -eq 3 -and $new.Count -eq 1 -and $old.Count -eq 1 -and
            $new[0].Group[0].route -ceq 'relay' -and $new[0].Group[0].attempts -eq 2 -and
            @($old[0].Group | Where-Object attempts -ne 0).Count -eq 0) 'The two genuine failures must annotate only the new session.'
        Check-28 (@(Log-28 guest 'GUEST_UPGRADE_ROUND round=').Count -eq 4 -and
            @(Log-28 guest 'GUEST_UPGRADE_ROUND_FAILED round=').Count -eq 3) 'Explicit rejoin carried over the old budget or completion count.'
        Wake-29 guest
        if (Present guest ChooseMissingVideo) { FillCurrent30 guest 1 'Series B - E02.mp4' }
        Seek30 host 9
        $afterPosition = AssertRoomPosition30 guest 9
        Record-28 'Explicit rejoin gives a new two-round budget and records only its two completed failures' @{
            position=$afterPosition; attempts=@(Log-28 guest 'GUEST_UPGRADE_ROUND round='); routes=$after
        }
    }
    Exit30 host
    $null = Until { Log-28 guest 'GUEST_ROOM_ENDED$' } 'the guest receives the room-ended message'
}
