. (Join-Path $PSScriptRoot 'Test-ShortViewing.ps1')

function Open-AccountUi([string]$Role, [string]$Label) {
    RoomAction30 $Role ShowAccounts
    $bili = Widget-28 $Role BilibiliAccountStatus
    $douyin = Widget-28 $Role DouyinAccountStatus
    Check-28 ((Widget-28 $Role ShowAccounts).Current.Name -eq '账号管理') 'Anonymous profiles must not show the combined mark.'
    Check-28 (!(Present $Role RoomLogin)) 'The old account button must be gone.'
    $shot = Save-ShortShot $Role "real-$Label-account"
    Record-28 "Account panel opens in $Label" @{ bilibili=$bili.Current.Name; douyin=$douyin.Current.Name; screenshot=$shot }
}

function Close-AccountUi([string]$Role) {
    RoomAction30 $Role CloseAccounts
    $null = Until { !(Present $Role CloseAccounts) } "$Role account panel closes"
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    try {
        $null = Until { Log-28 host 'BILI_ACCOUNT_STATE (signed-out|unavailable)' } 'anonymous Bilibili probe finishes' 40
        $null = Until { Log-28 host 'DOUYIN_ACCOUNT_STATE (signed-out|unavailable)' } 'anonymous Douyin probe finishes' 45
        Open-AccountUi host 'before-room'
        foreach ($official in @(
            @{ button='BilibiliOfficialAccount'; title='登录 B 站'; status='BilibiliLoginStatus'; close='ReturnFromBilibiliLogin' },
            @{ button='DouyinOfficialAccount'; title='抖音官方账号'; status='DouyinAccountPageStatus'; close='CloseDouyinAccountPage' }
        )) {
            RoomAction30 host $official.button
            $close = Until { OwnedElement-28 host $official.close } "$($official.title) belongs to the candidate" 15
            $status = Until {
                $item = OwnedElement-28 host $official.status
                if ($item -and $item.Current.Name -notmatch '^正在打开') { $item.Current.Name }
            } "$($official.title) produces an official navigation status" 34
            Record-28 "$($official.title) navigation" $status
            $close.GetCurrentPattern($invoke).Invoke()
            $null = Until { !(OwnedElement-28 host $official.close) } "$($official.title) closed" 15
        }
        Record-28 'Both platform login entrances open their own official dialog in the isolated candidate'
        Close-AccountUi host

        Submit31 host
        $code = RoomNumber31
        foreach ($role in 'guest','observer') {
            Submit31 $role $code
            $null = Widget-28 $role ExitRoom
        }
        foreach ($step in @(
            @{ mode='free'; name='自由同看' },
            @{ mode='cinema'; name='放映厅'; radio='RoomCinemaMode' },
            @{ mode='short'; name='短视频'; radio='RoomShortMode' },
            @{ mode='free-return'; name='自由同看'; radio='RoomFreeMode' }
        )) {
            if ($step.radio) {
                Open-29 host ShowMembers $step.radio
                Radio-Short host $step.radio
            }
            Open-29 guest ShowMembers RoomModeLabel
            $null = Until { (Widget-28 guest RoomModeLabel).Current.Name -eq $step.name } "guest sees $($step.name)"
            Open-AccountUi guest $step.mode
            Close-AccountUi guest
            if ($step.mode -eq 'short') {
                Check-28 (!(Widget-28 guest ShortNext).Current.IsEnabled) 'A follower has a disabled next button.'
                Check-28 (!(Widget-28 guest ShortEnding).Current.IsEnabled) 'A guest cannot edit room ending behavior.'
                Check-28 ((Widget-28 guest ShowShortSources).Current.Name -eq '我的来源') 'Sources icon is accessible.'
                Set-Sources guest @('DouyinFeatured','BilibiliRecommended')
                Set-ShortAutoEnd
                $null = Until { (Widget-28 guest ShortEnding).Current.Name -eq '自动上划' } 'room ending displayed on guest'
                Record-28 'Source controls and host-only ending synchronize through the actual room'
            } elseif ($step.mode -eq 'free-return') {
                Check-28 (!(Present guest ShowShortSources)) 'Leaving short mode hides the short sources button.'
                Check-28 (!(Present guest ShortEnding)) 'Leaving short mode hides the short ending button.'
            }
        }
        Check-28 ((RoomNumber31 -OpenPanel) -eq $code) 'The room keeps its code across viewing modes.'
    } finally {
        if ($script:relay -and !$script:relay.HasExited) {
            $script:relay.Kill()
            $null = $script:relay.WaitForExit(5000)
        }
    }
}
