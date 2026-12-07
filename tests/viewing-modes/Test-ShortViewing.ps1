. (Join-Path $PSScriptRoot '../room-code/Test-RoomCode.ps1')

function Initialize-Preview28Scenario {
    $one = Join-Path $FixtureDirectory 'Series A - E01.mp4'
    Set-FixtureProfile28 host @((LocalSlot-28 $one))
    Set-FixtureProfile28 guest @()
    Set-FixtureProfile28 observer @()
}

function Wake-29([string]$Role) {
    if (Present $Role ShowMembers) { return }
    $overlay = Until { ChromeFor $Role } "$Role playback controls"
    $target = [IntPtr]$overlay.Current.NativeWindowHandle
    Post-29 $Role $target 0x0204 2 ((300 -shl 16) -bor 220)
    Post-29 $Role $target 0x0205 0 ((300 -shl 16) -bor 220)
    if (!(Present $Role ShowMembers)) {
        $target = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
        Post-29 $Role $target 0x0100 9 0x000F0001
        Post-29 $Role $target 0x0101 9 ([int]0xC00F0001)
    }
    $null = Widget-28 $Role ShowMembers
}

function Radio-Short([string]$Role, [string]$Id) {
    (Widget-28 $Role $Id).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
}

function Save-ShortShot([string]$Role,[string]$Label,[switch]$Video) {
    $root = if ($Video) { WindowFor $Role } else { ChromeFor $Role }
    $handle = [IntPtr]$root.Current.NativeWindowHandle
    Check-28 ((WindowPid $handle) -eq (ProcessFor $Role).Id) "Wrong process for $Role screenshot."
    $null = ShotWindow $handle "$Role-$Label"
    "$Role-$Label.png"
}

function Set-Sources([string]$Role,[string[]]$Choices) {
    RoomAction30 $Role ShowShortSources
    foreach ($choice in $Choices) {
        $check = Until { OwnedElement-28 $Role "ShortSource$choice" } "$Role shows source $choice"
        $toggle = $check.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -ne [Windows.Automation.ToggleState]::On) { $toggle.Toggle() }
    }
    $city = Until { OwnedElement-28 $Role ShortSourceDouyinNearby } "$Role shows unavailable Douyin city"
    Check-28 (!$city.Current.IsEnabled) 'Unverified Nearby must be unavailable for rotation.'
    $close = OwnedElement-28 $Role CloseShortSources
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    $ancestor = $walker.GetParent($close)
    while ($ancestor -and !$ancestor.Current.NativeWindowHandle) { $ancestor = $walker.GetParent($ancestor) }
    if ($ancestor -and (WindowPid ([IntPtr]$ancestor.Current.NativeWindowHandle)) -eq (ProcessFor $Role).Id) {
        $null = ShotWindow ([IntPtr]$ancestor.Current.NativeWindowHandle) "$Role-sources"
    }
    $close.GetCurrentPattern($invoke).Invoke()
    $null = Until { !(OwnedElement-28 $Role CloseShortSources) } "$Role closed source settings"
}

function Set-ShortAutoEnd {
    CloseSidebar-28 host
    RoomAction30 host ShortEnding
    (Until { OwnedElement-28 host ShortEndingAutoAdvance } 'automatic advance menu item').GetCurrentPattern($invoke).Invoke()
}

function Next-Official([string]$Role,[string[]]$Seen,[string]$Reader = 'host') {
    $published = @(Log-28 host 'HOST_PLAYBACK short work').Count
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        RoomAction30 $Role ShortNext
        try {
            $null = Until { @(Log-28 host 'HOST_PLAYBACK short work').Count -gt $published } "$Role publishes a work from their sources" 80
            break
        } catch {
            if ($attempt -eq 2) { throw }
            Record-28 'The official source did not produce an accepted work on the first request' @(Log-28 $Role 'SHORT_FEED')
        }
    }
    Until {
        $entry = Log-28 $Reader 'DOUYIN_PLAYER_OPENED id=' | Select-Object -Last 1
        if ($entry -match ' id=(\d+) .* frame=(\d+)x(\d+) .* duration=([0-9.]+)' -and $Matches[1] -notin $Seen) {
            [pscustomobject]@{ id=$Matches[1]; width=$Matches[2]; height=$Matches[3]
                duration=[double]::Parse($Matches[4],[Globalization.CultureInfo]::InvariantCulture) }
        }
    } "the official Featured source plays a new work for $Role" 85
}

function Confirm-Work($Work) {
    foreach ($role in $Roles) {
        $null = Until { Log-28 $role "DOUYIN_PLAYER_OPENED id=$($Work.id) " } "$role decoded $($Work.id)" 85
        $null = Until {
            Log-28 $role "DOUYIN_PLAYER_APPLIED id=$($Work.id) .*frames=[1-9]" | Select-Object -First 1
        } "$role applied the same work with real video frames" 55
    }
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    try {
        Open-29 host ShowMembers CreateRoom
        if ($Case -eq 'ShortOn') {
            Radio-Short host CreateShortMode
            (Widget-28 host CreateDefaultControl).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        }
        Submit31 host
        $number = RoomNumber31
        Submit31 guest $number
        $null = Widget-28 guest ExitRoom
        Submit31 observer $number
        $null = Widget-28 observer ExitRoom
        $null = Until { (Widget-28 host RoomSummary).Current.Name -eq '3 人' } 'three admitted roles'

        if ($Case -eq 'ShortOff') {
            Seek30 host 12
            AssertRoomPosition30 host 12
            Open-29 host ShowMembers RoomShortMode
            Radio-Short host RoomShortMode
        }
        foreach ($role in $Roles) {
            $null = Until {
                Wake-29 $role
                Present $role ShowShortSources
            } "$role sees the short view"
        }
        if ($Case -eq 'ShortOn') {
            $null = Widget-28 guest ShortNext
            $null = Widget-28 observer ShortNext
            Permission30 $false -Member observer -SkipGuestWindow
        } else {
            Check-28 (!(Widget-28 guest ShortNext).Current.IsEnabled -and !(Widget-28 observer ShortNext).Current.IsEnabled) 'New guests should follow.'
            Permission30 $true -Member guest -SkipGuestWindow
        }
        $null = Until { (Widget-28 guest ShortNext).Current.IsEnabled } 'authorized guest can lead'
        $null = Until { !(Widget-28 observer ShortNext).Current.IsEnabled } 'observer cannot lead'
        Check-28 (!(Widget-28 guest ShortEnding).Current.IsEnabled) 'Only the host may edit short ending.'
        Check-28 ((Widget-28 host ShortLoop).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) 'Loop is default.'
        Record-28 'Three exact EXE roles and short-room permissions are ready' @{ mode=$Case }

        Set-Sources host @('DouyinFeatured','BilibiliRecommended')
        Set-Sources guest @('DouyinFeatured')
        $hostPrefs = Get-Content -LiteralPath (Join-Path $OutputDirectory 'profiles/host/short/short-sources.txt')
        $guestPrefs = Get-Content -LiteralPath (Join-Path $OutputDirectory 'profiles/guest/short/short-sources.txt')
        Check-28 ($hostPrefs[1] -eq 'DouyinFeatured' -and $hostPrefs[2] -eq 'BilibiliRecommended' -and $guestPrefs[1] -eq 'DouyinFeatured') 'Two profiles must preserve their own selected source order.'
        $first = Next-Official host @()
        Confirm-Work $first
        $playerShot = Save-ShortShot host 'official-video' -Video
        Wake-29 host
        $controlsShot = Save-ShortShot host 'official-controls'
        Record-28 'Official Featured work renders in three isolated WPF players' @{ work=$first; video=$playerShot; controls=$controlsShot }

        if ($Case -eq 'ShortOn') {
            RoomAction30 host ShortComments
            $comments = Until { Log-28 host 'WORK_SOCIAL_COMMENTS platform=douyin count=[1-9]' } 'the current player reads official comment rows' 30
            $latestWork = Log-28 host 'DOUYIN_PLAYER_OPENED' | Select-Object -Last 1
            Check-28 ($latestWork -match "id=$($first.id) ") 'The selected work remains open during comments.'
            $commentsShot = Save-ShortShot host 'official-comments' -Video
            Record-28 'The current work opens official comments inside the player' @{ work=$first.id; comments=$comments; screenshot=$commentsShot }
            ClickWidget host CloseWorkSocial
            $null = Until { !(Present host CloseWorkSocial) } 'the right-side comment panel closes'
            return
        }
        Open-29 host ShowMembers RoomShortMode
        CloseSidebar-28 host

        $second = Next-Official guest @($first.id)
        Confirm-Work $second
        $third = Next-Official host @($first.id,$second.id)
        Confirm-Work $third
        Record-28 'Host, guest, then host take turns using their independently saved sources' @($first.id,$second.id,$third.id)

        $loopBefore = @(Log-28 host 'HOST_PLAYBACK short end').Count
        Seek30 host ([Math]::Max(1, $third.duration - 2))
        $null = Until { @(Log-28 host 'HOST_PLAYBACK short end').Count -gt $loopBefore } 'the room accepts the natural platform end and loops' 30
        $null = Until { Log-28 observer "DOUYIN_PLAYER_APPLIED id=$($third.id) .*target=[0-3]\." } 'observer plays the same work again' 16
        Record-28 'Actual platform video end repeats the same work by default' $third.id

        Set-ShortAutoEnd
        $null = Until { Log-28 host 'HOST_PLAYBACK short end behavior AutoAdvance' } 'auto advance is authoritative'
        Seek30 host ([Math]::Max(1, $third.duration - 2))
        $fourth = Until {
            $entry = Log-28 host 'DOUYIN_PLAYER_OPENED id=' | Select-Object -Last 1
            if ($entry -match ' id=(\d+) .* frame=(\d+)x(\d+) .* duration=([0-9.]+)' -and $Matches[1] -ne $third.id) {
                [pscustomobject]@{ id=$Matches[1]; width=$Matches[2]; height=$Matches[3] }
            }
        } 'automatic advance obtains a new official work' 90
        Confirm-Work $fourth
        Record-28 'Room auto-advance uses the last manual leader and opens a different official work' $fourth

        Open-29 host ShowMembers RoomFreeMode
        Radio-Short host RoomFreeMode
        $null = Until { Log-28 host 'PLAYER_OPENED slot=1 .*target=12\.000 playing=False' | Select-Object -Last 1 } 'long source returns to its saved clock'
        $null = Until { !(Present host ShortMoreInteractions) } 'local playback hides the work interactions'
        Check-28 ((RoomNumber31 -OpenPanel) -eq $number) 'Room number must survive all mode switches.'
        Record-28 'Returning to the long mode retains the room and local video position'
    } finally {
        if ($script:relay -and !$script:relay.HasExited) {
            $script:relay.Kill()
            $null = $script:relay.WaitForExit(5000)
        }
    }
}
