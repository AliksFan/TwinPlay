. (Join-Path $PSScriptRoot 'Test-RoomCode.ps1')
$signalDirectory = $env:TP31_FILE_SIGNAL
$expectedGuest = $env:TP31_EXPECTED_GUEST
if (!$signalDirectory -or !(Test-Path -LiteralPath $signalDirectory -PathType Container)) {
    throw 'Set TP31_FILE_SIGNAL to an existing private directory shared by the two test PCs.'
}
if (!$expectedGuest -or $env:TP31_DIRECT_PORT -notmatch '^\d{1,5}$' -or
    [int]$env:TP31_DIRECT_PORT -notin 1..65535) {
    throw 'Set TP31_EXPECTED_GUEST to the test guest computer name and TP31_DIRECT_PORT to the host test port.'
}

function Initialize-Preview28Scenario {
    if ($Case -eq 'WanHost') {
        Set-FixtureProfile28 host @((LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E01.mp4')), $null)
    } else {
        Set-FixtureProfile28 guest @($null,$null,$null,$null)
    }
}

function Confirm-Socket31([string]$Role, [string]$Path) {
    $app = ProcessFor $Role
    $sockets = @(Connections31 $Role)
    if ($Path -eq 'Radmin') {
        $radmin = @(Get-NetAdapter | Where-Object { $_.Status -eq 'Up' -and $_.InterfaceDescription -like '*Radmin VPN*' } |
            ForEach-Object { Get-NetIPAddress -InterfaceIndex $_.InterfaceIndex -AddressFamily IPv4 })
        return @($sockets | Where-Object {
            $_.LocalAddress -in $radmin.IPAddress -and $_.RemoteAddress -like '26.*' -and
            (($Role -eq 'host' -and $_.LocalPort -eq [int]$env:TP31_DIRECT_PORT) -or
             ($Role -eq 'guest' -and $_.RemotePort -eq [int]$env:TP31_DIRECT_PORT))
        }).Count
    }
    $config = ConvertFrom-StringData (Get-Content -Raw -LiteralPath (Join-Path (Split-Path -Parent $app.Path) 'TwinPlay.relay.conf'))
    $relay = @([Net.Dns]::GetHostAddresses($config.host) | ForEach-Object IPAddressToString)
    $outgoing = @($sockets | Where-Object { $_.RemoteAddress -in $relay -and $_.RemotePort -eq [int]$config.port })
    Check-28 (!($outgoing | Where-Object { $_.LocalAddress -like '26.*' })) 'The cloud room socket is bound to a Radmin address.'
    $outgoing.Count
}

function Save-Player31([string]$Role) {
    $window = Until { WindowFor $Role } "$Role screenshot owner"
    $hwnd = [IntPtr]$window.Current.NativeWindowHandle
    Check-28 ((WindowPid $hwnd) -eq (ProcessFor $Role).Id) 'The selected window has the wrong process owner.'
    ShotWindow $hwnd "$Role-video" | Out-Null
    $frame = Join-Path $OutputDirectory "$Role-video.png"
    if (Test-Path -LiteralPath $frame) { $frame }
}

function Publish-Guest31([string]$Name, [string]$Path) {
    $files = @{ready='guest-ready.json';sample='guest-sample.json';screen='guest-screen.png'}
    $dest = Join-Path $signalDirectory $files[$Name]
    Copy-Item -LiteralPath $Path -Destination "$dest.next"
    Move-Item -LiteralPath "$dest.next" -Destination $dest -Force
}

function Host-WanRoom31 {
    Submit31 host
    $invite = Join-Path $signalDirectory 'invite.txt'
    [IO.File]::WriteAllText("$invite.new", (RoomNumber31), [Text.Encoding]::ASCII)
    [IO.File]::Move("$invite.new", $invite)
    $ready = Join-Path $signalDirectory 'guest-ready.json'
    $null = Until { Test-Path -LiteralPath $ready } 'cross-machine guest ready' 100
    $guest = Get-Content -Raw -LiteralPath $ready | ConvertFrom-Json
    Check-28 ($guest.hostname.Trim() -eq $expectedGuest -and $guest.path -in 'Radmin','Relay' -and $guest.socketCount -eq 1) 'Guest identity or room socket is unexpected.'
    $label = if ($guest.path -eq 'Radmin') { 'Radmin' } else { '云中转' }
    Wait-MemberPath31 host guest $label
    $socketCount = Confirm-Socket31 host $guest.path
    $expectedCount = if ($guest.path -eq 'Radmin') { 1 } else { 2 }
    Check-28 ($socketCount -eq $expectedCount) 'The host room sockets do not match the observed guest path.'
    $null = Until { Log-28 host 'HOST_ROSTER members=2\b' } 'two room members'
    Mute30 host
    RoomAction30 host TogglePlay
    $null = Until { Log-28 host 'HOST_PLAYBACK host Play .*playing=True' } 'host playback starts'
    Seek30 host 11
    $null = Until { Log-28 host 'HOST_PLAYBACK host Seek .*playing=True position=11\.000' } 'host UI seek reaches the room'
    Start-Sleep -Milliseconds 900
    RoomAction30 host TogglePlay
    $paused = @(Until { Log-28 host 'HOST_PLAYBACK host Pause .*playing=False position=\d+\.\d+ slot=1 ' } 'host publishes its paused state')[-1]
    Wake-29 host
    $position = [Math]::Round((Position host), 3)
    $frame = Save-Player31 host
    $samplePath = Join-Path $signalDirectory 'guest-sample.json'
    $null = Until { Test-Path -LiteralPath $samplePath } 'guest supplies decoded-frame measurement' 55
    $sample = Get-Content -Raw -LiteralPath $samplePath | ConvertFrom-Json
    Check-28 ([Math]::Abs($position - [double]$sample.position) -lt .6) 'Host and guest paused player positions differ.'
    Record-28 'Both machines followed the same room seek with independently decoded files' @{
        route=$guest.path; hostSockets=$socketCount; guestSockets=$guest.socketCount
        hostPosition=$position; guestPosition=$sample.position; hostPause=$paused; guestPause=$sample.pause
        hostFrame=[bool]$frame; guestFrame=$sample.frame
    }
    $null = Until { Test-Path -LiteralPath (Join-Path $signalDirectory 'finish.txt') } 'network path sampled' 70
    Exit30 host
    Record-28 'Host closed the cross-machine test room through the normal UI'
}

function Guest-WanRoom31 {
    Check-28 ((hostname) -eq $expectedGuest) 'Unexpected guest computer.'
    $numberFile = Join-Path $OutputDirectory 'room-number.private'
    $null = Until {
        $signal = Join-Path $signalDirectory 'invite.txt'
        if (!(Test-Path -LiteralPath $signal)) { return $false }
        Copy-Item -LiteralPath $signal -Destination $numberFile
        $true
    } 'private test room code' 90
    try { Submit31 guest ([IO.File]::ReadAllText($numberFile).Trim()) }
    finally { Remove-Item -LiteralPath $numberFile -ErrorAction SilentlyContinue }
    $null = Widget-28 guest ExitRoom
    ExpectSlots-28 guest @('_','_')
    Check-28 (@(Log-28 guest 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) 'The guest did not import exactly one playlist.'
    FillCurrent30 guest 1 'Series B - E02.mp4'
    Mute30 guest
    $null = Until { Log-28 guest 'GUEST_MEMBER_CONNECTED path=Relay$' } 'initial room admission through relay'
    $path = Until {
        if ((Log-28 guest 'GUEST_UPGRADE_STABLE path=Radmin$') -and (Confirm-Socket31 guest 'Radmin') -eq 1) {
            'Radmin'
        } elseif ((Log-28 guest 'GUEST_UPGRADE_ROUND_FAILED round=2$') -and (Confirm-Socket31 guest 'Relay') -eq 1) {
            'Relay'
        }
    } 'room selects Radmin or stays on relay after both attempts' 65
    if ($env:TP31_EXPECTED_PATH) { Check-28 ($path -eq $env:TP31_EXPECTED_PATH) 'The guest selected an unexpected room path.' }
    $sockets = Confirm-Socket31 guest $path
    Check-28 ($sockets -eq 1) 'The guest room socket does not match the selected path.'

    $readyFile = Join-Path $OutputDirectory 'ready.json'
    @{hostname=(hostname); path=$path; socketCount=$sockets} | ConvertTo-Json -Compress | Set-Content -LiteralPath $readyFile -Encoding ASCII
    Publish-Guest31 ready $readyFile
    $paused = @(Until { Log-28 guest 'GUEST_PLAYBACK .*playing=False position=(?:1[1-9]|2[0-5])\.\d+ slot=1 ' } 'guest receives the host pause' 65)[-1]
    $target = [double]([regex]::Match($paused,'position=(\d+\.\d+)').Groups[1].Value)
    $position = AssertRoomPosition30 guest $target
    $frame = Save-Player31 guest
    if ($frame -and (Get-Item -LiteralPath $frame).Length -le 2000000) { Publish-Guest31 screen $frame }
    $sample = Join-Path $OutputDirectory 'paused-sample.json'
    $data = @{position=$position; pause=$paused; frame=[bool]$frame; path=$path; socketCount=$sockets}
    $data | ConvertTo-Json -Compress | Set-Content -LiteralPath $sample -Encoding ASCII
    Publish-Guest31 sample $sample
    $null = Until {
        if (Log-28 guest 'GUEST_ROOM_ENDED') { return $true }
        $feedback = Widget guest RoomFeedbackText
        if ((Log-28 guest 'SOLO_PLAYBACK leave') -and $feedback -and $feedback.Current.Name -like '*房主已结束房间*') { return $true }
    } 'guest receives the room close' 110
    $data.roomEnded = $true
    $data | ConvertTo-Json -Compress | Set-Content -LiteralPath $sample -Encoding ASCII
    Publish-Guest31 sample $sample
    Record-28 'Guest decoded its own file, followed the cross-machine seek, and received room closure' $data
}

function Test-Preview28Scenario {
    if ($Case -eq 'WanHost') { Host-WanRoom31 } else { Guest-WanRoom31 }
}
