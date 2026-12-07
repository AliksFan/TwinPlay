. (Join-Path $PSScriptRoot 'Test-ShortViewing.ps1')

function Read-BiliWork([string]$Role,[string]$Previous = '') {
    $entry = Log-28 $Role 'BILI_PLAYER_OPENED .*bv=' | Select-Object -Last 1
    if ($entry -match ' bv=(BV[A-Za-z0-9]{10}) p=(\d+) cid=(\d+)') {
        $key = $Matches[1] + '/' + $Matches[2]
        if ($key -ne $Previous) {
            return [pscustomobject]@{ key=$key; bv=$Matches[1]; part=$Matches[2]; cid=$Matches[3] }
        }
    }
}

function Confirm-BiliWork($Work) {
    foreach ($role in $Roles) {
        $null = Until { Log-28 $role "BILI_PLAYER_OPENED .*bv=$($Work.bv) p=$($Work.part) cid=$($Work.cid)" } "$role opened the actual recommended Bilibili work" 72
        $null = Until { Log-28 $role "BILI_PLAYER_APPLIED .*playing=True cid=$($Work.cid)" } "$role applied the actual recommended Bilibili work" 25
    }
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    try {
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
        $null = Until { Log-28 host 'BILI_ACCOUNT_STATE signed-in' } 'unmodified host accesses its existing official Bilibili account' 45
        Set-Sources host @('BilibiliRecommended','DouyinRecommended')
        Set-Sources guest @('DouyinFeatured')
        Open-29 host ShowMembers RoomShortMode

        RoomAction30 host ShortNext
        $null = Until { Log-28 host 'SHORT_FEED source=BilibiliRecommended result=Ready' } 'the host production Bilibili feed returned a work' 52
        $bili = Until { Read-BiliWork guest } 'a follower receives the actual official Bilibili recommendation' 88
        Confirm-BiliWork $bili
        $biliShot = Save-ShortShot guest 'signed-bili-video' -Video
        Record-28 'Host leads from the production signed-in Bilibili recommendation' @{ work=$bili; video=$biliShot }

        $firstDouyin = Next-Official guest @() -Reader observer
        Confirm-Work $firstDouyin
        $null = Until { Log-28 guest 'SHORT_FEED source=DouyinFeatured result=Ready' } 'guest independently fetched the Featured work'
        $firstShot = Save-ShortShot observer 'guest-featured-video' -Video
        Record-28 'Guest leads from the independent official Douyin Featured channel' @{ work=$firstDouyin; video=$firstShot }

        $personal = Next-Official host @($firstDouyin.id) -Reader observer
        $null = Until { Log-28 host 'SHORT_FEED source=DouyinRecommended result=Ready' } 'the host uses its normal signed-in Douyin recommendation'
        Confirm-Work $personal
        $personalShot = Save-ShortShot observer 'signed-douyin-video' -Video
        Record-28 'Host rotation reaches the signed-in Douyin recommendation with both followers' @{ work=$personal; video=$personalShot }

        Open-29 host ShowMembers ShortLoop
        $priorEnds = @(Log-28 host 'HOST_PLAYBACK short end revision=').Count
        Seek30 host ([Math]::Max(1, $personal.duration - 2))
        $loop = Until {
            $ends = @(Log-28 host 'HOST_PLAYBACK short end revision=')
            if ($ends.Count -gt $priorEnds -and $ends[-1] -match 'position=0\.000 .*timeline=(\d+)') {
                [long]$Matches[1]
            }
        } 'a real Douyin media end starts a new timeline from zero' 35
        $applied = @{}
        foreach ($role in $Roles) {
            $applied[$role] = Until {
                Log-28 $role "DOUYIN_PLAYER_APPLIED id=$($personal.id) timeline=$loop .*playing=True" | Select-Object -Last 1
            } "$role decodes the same work on the new loop timeline" 55
        }
        Record-28 'All three returned to the same work and the follower caught up after platform recovery' @{
            work=$personal.id; loopTimeline=$loop; applied=$applied
        }

        Set-ShortAutoEnd
        $null = Until { Log-28 host 'HOST_PLAYBACK short end behavior AutoAdvance' } 'auto advance is authoritative'
        Seek30 host ([Math]::Max(1, $personal.duration - 2))
        $null = Until { Log-28 host 'SHORT_PICK_START .*automatic=True' } 'the last manual leader starts the authorized automatic fetch' 36
        $autoBili = Until { Read-BiliWork guest $bili.key } 'the room automatically returns to a new real signed-in Bilibili recommendation' 100
        Confirm-BiliWork $autoBili
        Record-28 'A real Douyin end advances to the next signed-in Bilibili recommendation for all three clients' $autoBili
    } finally {
        if ($script:relay -and !$script:relay.HasExited) {
            $script:relay.Kill()
            $null = $script:relay.WaitForExit(5000)
        }
    }
}
