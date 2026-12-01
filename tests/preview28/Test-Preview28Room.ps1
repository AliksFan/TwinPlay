function Initialize-Preview28Scenario {
    $blue = LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E01.mp4')
    $orange = LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E03.mp4')
    $bv = [ordered]@{ Bvid='BV1Kb411W75N'; Part=2; Cid=0; EpisodeId=0; SeasonId=0 }
    $ep = [ordered]@{ Part=5; Cid=0; EpisodeId=36425; SeasonId=0 }
    $slots = switch ($Case) {
        Room { ,@($blue,$null,$null,$null,$orange,$null) }
        Mixed { ,@($blue,$bv,$null,$ep,$null) }
        Empty { ,@($null,$null,$null) }
        Zero { ,@() }
        default { throw "Unknown room scenario $Case" }
    }
    Set-FixtureProfile28 host $slots
    foreach ($role in $Roles | Where-Object { $_ -ne 'host' }) {
        Set-FixtureProfile28 $role @($orange,$blue,$orange,$blue,$orange,$blue,$orange,$blue)
    }
}

function Join-28([string]$Role,[switch]$HostRole,[string]$ErrorPattern) {
    OpenPanel-28 $Role ShowMembers Submit
    $mode = if ($HostRole) { 'HostMode' } else { 'JoinMode' }
    (Widget-28 $Role $mode).GetCurrentPattern($selection).Select()
    (Widget-28 $Role Nickname).GetCurrentPattern($value).SetValue("QA-$Role")
    if (!$HostRole) { (Widget-28 $Role HostAddress).GetCurrentPattern($value).SetValue($session.address) }
    ClickWidget $Role Submit
    if ($ErrorPattern) {
        $feedback = Until {
            $message = (Widget $Role Feedback).Current.Name
            if ($message -match $ErrorPattern) { $message }
        } "$Role join error $ErrorPattern" 18
        CloseSidebar-28 $Role
        return $feedback
    }
    $null = Widget-28 $Role ExitRoom
    CloseSidebar-28 $Role
}

function Current-28([int]$Number) {
    foreach ($role in 'host','guest','observer') {
        $null = Until { (Widget $role EpisodeName).Current.HelpText -eq "第 $Number 集" } "$role at room slot $Number" 16
    }
}

function StateAfter-28([string]$Action,[int]$Slot,[bool]$Playing,[int]$Before) {
    $line = Until {
        $lines = @(Log-28 host "HOST_PLAYBACK .* $Action ")
        if ($lines.Count -gt $Before) { $lines[-1] }
    } "room $Action from guest"
    Check-28 ($line -match "playing=$Playing position=0\.000 slot=$Slot\b") "Expected zero-start switch: $line"
    Current-28 $Slot
    $line
}

function Grant-28 {
    OpenPanel-28 host ShowMembers ExitRoom
    $byId = [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, 'MemberMore')
    $button = Until { (ChromeFor host).FindAll($desc, $byId) |
        Where-Object { (Visible $_) -and $_.Current.Name -like '*QA-guest' } | Select-Object -First 1 } 'QA-guest member menu'
    Click-28 host $button
    $permission = Until { OwnedElement-28 host MemberPermission } 'guest grant menu'
    Check-28 ($permission.Current.Name -eq '授予控制 · QA-guest') "Unexpected permission item $($permission.Current.Name)."
    Click-28 host $permission
    $null = Until { Log-28 host 'HOST_PERMISSION .*allowed=True' } 'host grants playback control'
    CloseSidebar-28 host
}

function Nav-28([string]$Role,[string]$Id,[bool]$Enabled) {
    Controls-28 $Role
    $null = Until { (Widget-28 $Role $Id).Current.IsEnabled -eq $Enabled } "$Role $Id enabled=$Enabled"
}

function VerifyLegacy-28 {
    $legacy = (Get-Item -LiteralPath (Join-Path $PriorRelease 'TwinPlay.exe')).FullName
    $legacyHash = (Get-FileHash -LiteralPath $legacy).Hash
    Check-28 ($legacyHash -eq '9DB85292A207BEF89C3DD09A37825E3697482A44ACCC20CE08E56D807193D471') 'Unexpected preview.27 baseline.'
    Start-Preview28Role legacy $legacy
    $errorText = Join-28 legacy -ErrorPattern 'TwinPlay 版本不匹配'
    OpenPanel-28 legacy ShowMembers Submit
    $shot = Shot-28 legacy 'protocol-9-rejected'
    Stop-Preview28Role legacy
    Record-28 'The actual preview.27 client explicitly rejected by preview.28' @{
        version='0.1.0-preview.27'; sha256=$legacyHash; feedback=$errorText; screenshot=$shot
    }
}

function Test-Preview28Scenario {
    if ($Case -ne 'Room') {
        $expected = switch ($Case) {
            Mixed { ,@('_','BV1Kb411W75N/2','_','ep36425/5','_') }
            Empty { ,@('_','_','_') }
            Zero { ,@() }
        }
        Join-28 host -HostRole
        Join-28 guest
        ExpectSlots-28 guest $expected
        $applied = @(Log-28 guest "GUEST_PLAYLIST_APPLIED length=$($expected.Count)\b")
        Check-28 ($applied.Count -eq 1) "Expected one application of the $Case room table."
        Episodes-28 guest
        Record-28 "$Case room table replaces all eight prior local slots" @{
            applied=$applied; persisted=@((Profile-28 guest).Current.Slots)
            visibleRows=@(Rows-28 guest); screenshot=(Shot-28 guest "joined-$Case")
        }
        return
    }

    $lineBefore = (Get-FileHash -LiteralPath (Path-28 observer)).Hash
    $failed = Join-28 observer -ErrorPattern '连接失败|无法连接'
    Check-28 ((Get-FileHash -LiteralPath (Path-28 observer)).Hash -eq $lineBefore) 'Failed join changed the guest table.'
    Episodes-28 observer
    Record-28 'Connection failure preserved the existing table byte for byte' @{
        feedback=$failed; sha256=$lineBefore; visibleRows=@(Rows-28 observer); screenshot=(Shot-28 observer 'failed-join-preserved')
    }
    CloseSidebar-28 observer

    Join-28 host -HostRole
    Join-28 guest
    Join-28 observer
    $null = Until { Log-28 host 'HOST_ROSTER members=3\b' } 'three independent app processes in the room'
    $pids = @($session.processes.host.id,$session.processes.guest.id,$session.processes.observer.id)
    Check-28 (@($pids | Sort-Object -Unique).Count -eq 3) 'Expected three independent processes.'
    foreach ($role in 'guest','observer') {
        ExpectSlots-28 $role @('_','_','_','_','_','_')
        Check-28 (@(Log-28 $role 'GUEST_PLAYLIST_APPLIED length=6\b').Count -eq 1) "$role did not apply exactly one host table."
    }
    Current-28 1
    Record-28 'Three independent candidate processes and local-only host table; tails replaced' @{
        ids=$pids; host=@(Log-28 host 'HOST_ROSTER members=3'); Guest=@(Log-28 guest 'GUEST_PLAYLIST_APPLIED')
        observer=@(Log-28 observer 'GUEST_PLAYLIST_APPLIED')
    }

    VerifyLegacy-28
    Nav-28 host PreviousEpisode $false
    Nav-28 observer NextEpisode $false
    $switchBefore = @(Log-28 host 'HOST_PLAYBACK .* (PreviousEpisode|NextEpisode) ').Count
    Click-28 observer (Widget-28 observer NextEpisode)
    Start-Sleep -Milliseconds 400
    Check-28 (@(Log-28 host 'HOST_PLAYBACK .* (PreviousEpisode|NextEpisode) ').Count -eq $switchBefore) 'Follower click switched the room.'
    Current-28 1
    Record-28 'First boundary and unauthorized physical Next click' @{ screenshot=(Shot-28 observer 'follower-next-disabled') }

    $blue = Join-Path $FixtureDirectory 'Series A - E01.mp4'
    $green = Join-Path $FixtureDirectory 'Series B - E02.mp4'
    $orange = Join-Path $FixtureDirectory 'Series A - E03.mp4'
    Fill-28 guest 1 $blue -Canvas
    Fill-28 guest 3 $green
    CloseSidebar-28 guest
    Fill-28 observer 5 $orange
    CloseSidebar-28 observer
    Grant-28
    Nav-28 guest NextEpisode $true

    Controls-28 host
    $seek = Widget-28 host SeekVideo
    $null = Until { $seek.GetCurrentPattern($range).Current.Maximum -ge 70 } 'host decoded local test clip'
    $seek.GetCurrentPattern($range).SetValue(11)
    $null = Until { [Math]::Abs((Position host) - 11) -lt .8 } 'host seeks paused to 11 seconds'
    $count = @(Log-28 host 'HOST_PLAYBACK .* NextEpisode ').Count
    Controls-28 guest
    Click-28 guest (Widget-28 guest NextEpisode)
    $paused = StateAfter-28 NextEpisode 3 $false $count
    $greenOpen = Until { Log-28 guest 'PLAYER_OPENED slot=3 .*target=0\.000 playing=False' } 'guest-only VLC source opens paused at zero' 20
    $null = Until { Log-28 host 'PLAYER_EPISODE_MISSING slot=3' } 'host does not have the only guest source'
    $null = Until { Log-28 observer 'PLAYER_EPISODE_MISSING slot=3' } 'observer has no source at guest-only slot'
    Record-28 'Authorized guest skips globally empty slot 2 onto its exclusive source at slot 3 while paused' @{
        state=$paused; decoder=$greenOpen; screenshot=(Shot-28 guest 'guest-only-source-paused-zero')
    }

    $count = @(Log-28 host 'HOST_PLAYBACK .* PreviousEpisode ').Count
    Controls-28 guest
    Click-28 guest (Widget-28 guest PreviousEpisode)
    $reverse = StateAfter-28 PreviousEpisode 1 $false $count
    Nav-28 guest PreviousEpisode $false
    Click-28 guest (Widget-28 guest TogglePlay)
    $null = Until { Log-28 host 'HOST_PLAYBACK .* Play .*playing=True .*slot=1\b' } 'authorized guest starts playback'
    foreach ($number in 3,5) {
        $count = @(Log-28 host 'HOST_PLAYBACK .* NextEpisode ').Count
        Controls-28 guest
        Click-28 guest (Widget-28 guest NextEpisode)
        $step = StateAfter-28 NextEpisode $number $true $count
        Record-28 "Authorized guest switches playing to slot $number from the zero anchor" $step
    }
    Nav-28 guest NextEpisode $false
    Nav-28 host NextEpisode $false
    $null = Until { Log-28 observer 'PLAYER_OPENED slot=5 .*playing=True' } 'observer decoded slot 5 in sync' 20
    $null = Until { Log-28 host 'PLAYER_OPENED slot=5 .*playing=True' } 'host decoded slot 5 in sync' 20
    Record-28 'Previous skips empty slot 2; Next stops at final available source ahead of trailing blank' @{
        reverse=$reverse; host=(Shot-28 host 'final-available-host'); observer=(Shot-28 observer 'final-available-observer')
    }

    Fill-28 host 4 $orange
    CloseSidebar-28 host
    $heartbeats = @(Log-28 guest 'GUEST_SYNC ').Count
    $null = Until { @(Log-28 guest 'GUEST_SYNC ').Count -gt $heartbeats } 'guest receives a heartbeat after host edits' 16
    ExpectSlots-28 guest @('Series A - E01.mp4','_','Series B - E02.mp4','_','_','_')
    ExpectSlots-28 observer @('_','_','_','_','Series A - E03.mp4','_')
    Check-28 (@(Log-28 guest 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) 'Host edit or heartbeat re-applied the join table.'
    Record-28 'Guest and observer local fills survive host edits and a subsequent heartbeat' @{
        guest=@((Profile-28 guest).Current.Slots); observer=@((Profile-28 observer).Current.Slots)
        lastSync=@(Log-28 guest 'GUEST_SYNC ')[-1]
    }
}
