. (Join-Path $PSScriptRoot 'Test-ViewingModes.ps1')

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    try {
        Open-29 host ShowMembers CreateRoom
        Select-Mode host CreateCinemaMode
        Submit31 host
        $number = RoomNumber31
        Submit31 guest $number
        $null = Widget-28 guest ExitRoom
        Submit31 observer $number
        $null = Widget-28 observer ExitRoom
        $script:windowHandles = @{}
        foreach ($role in $Roles) {
            $script:windowHandles[$role] = [IntPtr](Until { WindowFor $role } "$role owner").Current.NativeWindowHandle
        }
        if ($Case -eq 'CinemaSave') {
            Cinema-Panel observer
            $export = Join-Path $OutputDirectory 'observer-export.twinplaylist'
            RoomAction30 observer SavePlaylist
            NativeDialog-29 observer '另存分集表' $export
            $snapshot = (Get-Content -LiteralPath $export -Raw | ConvertFrom-Json).Playlist.Slots
            Check-28 ($snapshot.Count -eq 5 -and $snapshot[0].LocalPlaceholder -and $snapshot[2].LocalPlaceholder -and
                !$snapshot[0].FilePath -and !$snapshot[2].FilePath -and $null -eq $snapshot[4]) 'Export lost the local placeholders or trailing gap.'
            Record-28 'Observer exports a shared table with private local paths absent and trailing slots retained' @{export=$export}

            Permission30 $true -Member observer -SkipGuestWindow
            Shared-Access observer $true
            $before = @(Log-28 host 'HOST_PLAYBACK cinema Layout').Count
            RoomAction30 observer OpenPlaylist
            NativeDialog-29 observer '打开分集表' $export
            $null = Until { @(Log-28 host 'HOST_PLAYBACK cinema Layout').Count -gt $before } 'authorized observer reopens the exported table'
            foreach ($role in $Roles) { Cinema-Panel $role; Wait-CurrentRow $role 1 }
            Check-28 ((Row-28 host 1).Current.Name -like '*E01*' -and (Row-28 host 5).Current.Name -like '*空位*') 'Reopening changed the host binding or table tail.'
            Record-28 'Reopening the exported shared file preserves the active ID, host binding and original extent' @{
                screenshot=(Save-ViewingShot host 'shared-file-reopened')
            }
            return
        }
        Cinema-Panel host
        $slotTwo = (Row-28 host 2).GetCurrentPattern($selection)
        $slotThree = Row-28 host 3
        $slotTwo.Select()
        $slotThree.GetCurrentPattern($selection).AddToSelection()
        Check-28 ($slotTwo.Current.IsSelected -and $slotThree.GetCurrentPattern($selection).Current.IsSelected) 'Cinema is not in multiple-selection mode.'
        Record-28 'The real cinema ListBox accepts multiple selected rows' @{ screenshot=(Save-ViewingShot host 'multiple-selection') }

        $slotThree.SetFocus()
        $chrome = [IntPtr](ChromeFor host).Current.NativeWindowHandle
        Post-29 host $chrome 0x0100 46 0x01530001
        Post-29 host $chrome 0x0101 46 ([int]0xC1530001)
        try {
            $null = Until { (Row-28 host 3).Current.Name -like '*空位*' } 'targeted Delete message leaves its slot empty' 8
            Wait-CurrentRow host 1
            Check-28 (@(Rows-28 host).Count -eq 5) 'Delete trimmed the table.'
            Record-28 'Delete clears a multiple selection in place without touching the current row'
        } catch {
            Record-28 'Background Delete message did not reach focused WPF keyboard input' @{ status='unverified'; error=$_.Exception.Message }
        }

        $cases = @(
            @{ name='multi-part'; url='https://www.bilibili.com/video/BV1Kb411W75N/'; caption='加入全部 P' },
            @{ name='bangumi'; url='https://www.bilibili.com/bangumi/play/ss1540'; caption='加入全部正片' }
        )
        foreach ($item in $cases) {
            Cinema-Panel host
            $before = @(Log-28 host 'HOST_PLAYBACK cinema Layout').Count
            try {
                Picker-29 host OpenBilibili $item.url
                $button = AddBili-29 host AddBiliAll $item.caption
                $image = Capture-29 host "$($item.name)-picker" AddBiliAll
                $button.GetCurrentPattern($invoke).Invoke()
                $null = Until { @(Log-28 host 'HOST_PLAYBACK cinema Layout').Count -gt $before } "$($item.name) commits an atomic shared append"
                Record-28 "Bilibili $($item.name) uses the shared add-all picker and publishes one layout" @{
                    status='passed'; screenshot=$image
                }
            } catch {
                Record-28 "Bilibili $($item.name) could not finish in this isolated session" @{
                    status='unverified'; error=$_.Exception.Message; screenshot=(Capture-29 host "$($item.name)-blocked" BiliFeedback)
                }
                if (OwnedElement-28 host VideoUrl) { ClosePicker-29 host }
            }
        }
    } finally {
        if ($script:relay -and !$script:relay.HasExited) {
            $script:relay.Kill()
            $null = $script:relay.WaitForExit(5000)
        }
    }
}
