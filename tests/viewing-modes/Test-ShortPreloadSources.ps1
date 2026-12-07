. (Join-Path $PSScriptRoot 'Test-ShortViewing.ps1')

function Tile-ShortWindows {
    Add-Type -AssemblyName System.Windows.Forms
    $area = [Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $width = [Math]::Floor($area.Width / 2)
    $height = [Math]::Floor($area.Height / 2)
    for ($i = 0; $i -lt $Roles.Count; $i++) {
        $role = $Roles[$i]
        $window = (WindowFor $role).Current.NativeWindowHandle
        Check-28 ((WindowPid ([IntPtr]$window)) -eq (ProcessFor $role).Id) "Wrong process for $role window placement."
        $x = $area.Left + ($i % 2) * $width
        $y = $area.Top + [Math]::Floor($i / 2) * $height
        # Keep the three compositor surfaces uncovered in the runner's inactive desktop.
        Check-28 ([TwinPlayAcceptanceWindow]::SetWindowPos([IntPtr]$window, [IntPtr]::Zero,
            $x, $y, $width, $height, 0x0014)) "Could not place $role without activation."
    }
}

function Wait-OwnCandidate([string]$Role,[string]$Source,[string]$Previous = '') {
    Until {
        $entry = Log-28 $Role "SHORT_RESERVED .*source=$Source " | Select-Object -Last 1
        if ($entry -match ' url=(\S+)$' -and $Matches[1] -ne $Previous) { $Matches[1] }
    } "$Role selected a new candidate from the official $Source feed" 95
}

function Confirm-Preload([string]$Url) {
    $key = [regex]::Escape($Url)
    $ready = @{}
    foreach ($role in $Roles) {
        try {
            $ready[$role] = Until { Log-28 $role "SHORT_PRELOAD_(READY |UNAVAILABLE )url=$key(?: |$)" | Select-Object -Last 1 } "$role prepared $Url in the hidden player" 70
        } catch { $ready[$role] = $_.Exception.Message }
    }
    Record-28 'Room members prepared the official candidate while muted' @{url=$Url; readiness=$ready}
    $ready
}

function Confirm-FirstFrames([string]$Url, [hashtable]$Ready) {
    $key = [regex]::Escape($Url)
    $frames = @{}
    $failures = @()
    foreach ($role in $Roles) {
        try {
            $frames[$role] = Until { Log-28 $role "SHORT_FIRST_FRAME .*url=$key$" | Select-Object -Last 1 } "$role presented $Url" 55
            if ($frames[$role] -notlike '*path=warm*') {
                $reason = if ($Ready[$role] -like '*SHORT_PRELOAD_READY*') { 'reopened a prepared player' } else { 'candidate unavailable' }
                $failures += "${role}: $reason for $Url"
            }
        } catch { $failures += $_.Exception.Message }
    }
    Record-28 'First frames after the official next action' @{url=$Url; frames=$frames; failures=$failures}
    $failures
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    try {
        Tile-ShortWindows
        Open-29 host ShowMembers CreateRoom
        Radio-Short host CreateShortMode
        Submit31 host
        $number = RoomNumber31
        foreach ($role in 'guest','observer') {
            Submit31 $role $number
            $null = Widget-28 $role ExitRoom
        }
        Permission30 $true -Member guest -SkipGuestWindow
        $null = Until { !(Widget-28 observer ShortNext).Current.IsEnabled } 'observer remains a follower'
        $hostSource = if ($env:TP_VIEWING_HOST_BILI_PROFILE) { 'BilibiliRecommended' } else { 'DouyinRecommended' }
        $account = if ($env:TP_VIEWING_HOST_BILI_PROFILE) { 'BILI' } else { 'DOUYIN' }
        Record-28 'Account status before the official feed read' @(Log-28 host "${account}_ACCOUNT_STATE")
        Set-Sources host @($hostSource)
        Set-Sources guest @('DouyinFeatured')
        $first = Wait-OwnCandidate host $hostSource
        $firstReady = Confirm-Preload $first
        $second = $null
        $failures = @()
        try {
            $second = Wait-OwnCandidate guest 'DouyinFeatured'
            Check-28 ($first -ne $second) 'The two owners reserved different official works.'
            $secondReady = Confirm-Preload $second
        } catch {
            $failures += $_.Exception.Message
            Record-28 'The guest did not reserve a distinct official work before the host switch' @(Log-28 guest 'SHORT_FEED')
        }
        RoomAction30 host ShortNext
        $failures += @(Confirm-FirstFrames $first $firstReady)
        if ($second -and $first -ne $second) {
            RoomAction30 guest ShortNext
            $failures += @(Confirm-FirstFrames $second $secondReady)
        }
        $third = Wait-OwnCandidate host $hostSource $first
        $thirdReady = Confirm-Preload $third
        RoomAction30 host ShortNext
        $failures += @(Confirm-FirstFrames $third $thirdReady)
        if ($failures.Count) { throw ($failures -join '. ') }
    } finally {
        if ($script:relay -and !$script:relay.HasExited) {
            $script:relay.Kill()
            $null = $script:relay.WaitForExit(5000)
        }
    }
}
