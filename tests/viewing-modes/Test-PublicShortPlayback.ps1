. (Join-Path $PSScriptRoot 'Test-ShortViewing.ps1')

function Send-Replay([Diagnostics.Process]$Driver,[string]$Command) {
    $Driver.StandardInput.WriteLine($Command)
    $pending = $Driver.StandardOutput.ReadLineAsync()
    if (!$pending.Wait(12000)) { throw "Replay driver did not answer $Command." }
    $pending.Result
}

function Find-ReplayChat([string]$Role) {
    $controls = ChromeFor $Role
    if (!$controls) { return }
    $text = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::Text)
    foreach ($row in $controls.FindAll($desc,$text)) {
        if ((Visible $row) -and $row.Current.AutomationId -match '^ChatRow\d+$' -and
            $row.Current.Name -match 'Public replay test chat') { return $true }
    }
}

function Open-PublicComments([string]$Role, [string]$Platform) {
    $before = @(Log-28 $Role "WORK_SOCIAL_PANEL platform=$Platform action=comments").Count
    $beforeComments = @(Log-28 $Role "WORK_SOCIAL_COMMENTS platform=$Platform").Count
    RoomAction30 $Role ShortComments
    $close = Widget-28 $Role CloseWorkSocial
    $shown = Until {
        (Log-28 $Role "WORK_SOCIAL_PANEL platform=$Platform action=comments") | Select-Object -Skip $before
    } "$Platform official comments mounted in the player" 25
    $read = Until {
        (Log-28 $Role "WORK_SOCIAL_COMMENTS platform=$Platform count=[1-9]") | Select-Object -Skip $beforeComments
    } "$Platform official comments contain at least one real entry" 35
    $window = ChromeFor $Role
    Check-28 ($null -ne $window.FindFirst($desc, [Windows.Automation.PropertyCondition]::new(
        $uia::AutomationIdProperty, 'CloseWorkSocial'))) 'The close action belongs to the player overlay.'
    Record-28 "$Platform official comments mount in the existing player" @{
        signal=$shown; entries=$read; view=(Save-ShortShot $Role "$Platform-comments" -Video)
        shell=(Save-ShortShot $Role "$Platform-comments-shell")
    }
    $close
}

function Assert-PublicFavoriteGate([string]$Role, [string]$Platform) {
    RoomAction30 $Role ShortFavorite
    $status = Until { Log-28 $Role "WORK_SOCIAL_SIGNED_OUT platform=$Platform action=favorite" } "$Platform anonymous favorites give an in-player sign-in message" 16
    Record-28 "$Platform official favorites require the local account" @{
        signal=$status; shell=(Save-ShortShot $Role "$Platform-favorite-signed-out")
    }
    (Widget-28 $Role CloseWorkSocial).GetCurrentPattern($invoke).Invoke()
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    $driver = $null
    try {
        $info = [Diagnostics.ProcessStartInfo]::new($env:TP_VIEWING_PUBLIC_DRIVER)
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
        $info.EnvironmentVariables['TWINPLAY_LOG_DIR'] = $record.logDirectory
        $driver = [Diagnostics.Process]::Start($info)
        [ordered]@{ id=$driver.Id; path=$driver.Path; startTicks=$driver.StartTime.ToUniversalTime().Ticks.ToString() } |
            ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $OutputDirectory 'public-driver.json')
        $code = $driver.StandardOutput.ReadLineAsync()
        Check-28 ($code.Wait(12000) -and $code.Result -match '^\d{8}$') 'Local partner host opened a room number.'
        foreach ($role in $Roles) {
            Submit31 $role $code.Result
            $null = Widget-28 $role ExitRoom
        }
        Check-28 ((Send-Replay $driver bilibili) -eq 'Applied') 'Public Bilibili candidate accepted.'
        foreach ($role in $Roles) {
            $null = Until { Log-28 $role 'BILI_PLAYER_OPENED .*bv=BV1Kb411W75N p=2 cid=84319446' } "$role plays the exact Bilibili P2" 52
            $null = Until { Log-28 $role 'BILI_PLAYER_APPLIED .*playing=True cid=84319446' } "$role applies the official Bilibili video" 24
        }
        $biliShot = Save-ShortShot guest 'public-bili-video' -Video
        Wake-29 guest
        $biliControls = Save-ShortShot guest 'public-bili-controls'
        RoomAction30 guest ShortMoreInteractions
        $bili = Until { Log-28 guest 'BILI_PLAYER_INTERACTIONS .*BV1Kb411W75N/\?p=2' } 'read exact Bilibili work interactions' 36
        $coin = Until { OwnedElement-28 guest ShortInteractionCoin } 'Bilibili has a coin command'
        Check-28 $coin.Current.IsEnabled 'Bilibili coin opens the official control.'
        Record-28 'Both isolated players decode the exact Bilibili second part' @{ interactions=$bili; video=$biliShot; controls=$biliControls }

        (Open-PublicComments guest bilibili).GetCurrentPattern($invoke).Invoke()
        Assert-PublicFavoriteGate guest bilibili
        RoomAction30 guest ShortComments
        $null = Widget-28 guest CloseWorkSocial

        Check-28 ((Send-Replay $driver douyin) -eq 'Applied') 'Public Douyin candidate accepted.'
        $work = [pscustomobject]@{ id='7712737964660477224' }
        Confirm-Work $work
        $douyinShot = Save-ShortShot observer 'public-douyin-video' -Video
        Record-28 'Both viewers change to the same real Douyin work through the room' @{ video=$douyinShot; work=$work }
        RoomAction30 observer ShortMoreInteractions
        $null = Until { OwnedElement-28 observer ShortInteractionCopy } 'Douyin menu contains the work-only link'
        Check-28 (!(OwnedElement-28 observer ShortInteractionCoin)) 'Douyin must not offer coin.'
        $null = Until { OwnedElement-28 observer ShortInteractionFollow } 'Douyin follow action'
        $null = Until { !(Present guest CloseWorkSocial) } 'Changing platforms closes the previous work panel' 12
        (Open-PublicComments observer douyin).GetCurrentPattern($invoke).Invoke()
        Assert-PublicFavoriteGate observer douyin


        Check-28 ((Send-Replay $driver 'drop-first') -eq 'Dropped') 'Isolated guest stream closed.'
        $null = Until { Log-28 guest 'GUEST_MEMBER_RECONNECTING' } 'guest detects a real transport break' 16
        $null = Until { Log-28 guest 'GUEST_MEMBER_RESUMED' } 'same guest reconnects to the room' 34
        Check-28 ((Send-Replay $driver chat) -eq 'True') 'Room delivered a message after recovery.'
        $null = Until { Find-ReplayChat guest } 'reconnected guest renders room chat' 12
        Record-28 'A reconnected exact EXE role still receives room chat'

        Check-28 ((Send-Replay $driver bilibili) -eq 'Applied') 'The room accepts a new Bilibili selection.'
        foreach ($role in $Roles) {
            $null = Until { @(Log-28 $role 'BILI_PLAYER_OPENED .*bv=BV1Kb411W75N p=2 cid=84319446').Count -ge 2 } "$role follows Bilibili again" 45
        }
        Record-28 'Both viewers switch back to Bilibili after recovery'
    } finally {
        if ($driver -and !$driver.HasExited) {
            $driver.StandardInput.Close()
            if (!$driver.WaitForExit(5000)) { $driver.Kill() }
        }
        if ($script:relay -and !$script:relay.HasExited) {
            $script:relay.Kill()
            $null = $script:relay.WaitForExit(5000)
        }
    }
}
