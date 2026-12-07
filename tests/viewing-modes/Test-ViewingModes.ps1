. (Join-Path $PSScriptRoot '../room-code/Test-RoomCode.ps1')

function Initialize-Preview28Scenario {
    $script:episodeOne = Join-Path $FixtureDirectory 'Series A - E01.mp4'
    $script:episodeThree = Join-Path $FixtureDirectory 'Series A - E03.mp4'
    $script:personal = Join-Path $FixtureDirectory 'Series B - E02.mp4'
    Set-FixtureProfile28 host @((LocalSlot-28 $episodeOne), $null, (LocalSlot-28 $episodeThree), $null, $null)
    Set-FixtureProfile28 guest @((LocalSlot-28 $personal), (LocalSlot-28 $personal), (LocalSlot-28 $personal), $null)
    Set-FixtureProfile28 observer @()
}

function Wake-29([string]$Role) {
    $null = Until {
        if (Present $Role ShowMembers) { return $true }
        $overlay = ChromeFor $Role
        if ($overlay) {
            $target = [IntPtr]$overlay.Current.NativeWindowHandle
            Post-29 $Role $target 0x0204 2 ((300 -shl 16) -bor 220)
            Post-29 $Role $target 0x0205 0 ((300 -shl 16) -bor 220)
        }
        $main = WindowFor $Role
        if ($main) {
            $target = [IntPtr]$main.Current.NativeWindowHandle
            Post-29 $Role $target 0x0100 9 0x000F0001
            Post-29 $Role $target 0x0101 9 ([int]0xC00F0001)
        }
    } "$Role shows room controls" 18
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class TwinPlayCinemaSaveDialog
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr argument,
        string text, uint options, uint timeout, out IntPtr result);
}
'@

function NativeDialog-29([string]$Role,[string]$Title,[string]$Path) {
    $owner = $script:windowHandles[$Role]
    $handle = Until {
        $dialog = [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title)
        if ($dialog -ne [IntPtr]::Zero) { $dialog }
    } "$Role native dialog $Title"
    Check-28 ((WindowPid $handle) -eq (ProcessFor $Role).Id) 'Wrong native dialog owner.'
    if ($Path -and $Title -eq '另存分集表') {
        $dialogRoot = $uia::FromHandle($handle)
        $fileNameHost = Until { Control $dialogRoot 'FileNameControlHost' } "$Role Save As filename host"
        $inputField = Until { Control $fileNameHost '1001' } "$Role Save As filename"
        $save = Until { Control $dialogRoot '1' } "$Role Save As button"
        $pattern = $null
        if ($inputField.TryGetCurrentPattern($value,[ref]$pattern)) { $pattern.SetValue($Path) }
        else {
            $editHandle = [IntPtr]$inputField.Current.NativeWindowHandle
            Check-28 ($editHandle -ne [IntPtr]::Zero -and (WindowPid $editHandle) -eq (ProcessFor $Role).Id) 'Save As filename HWND is unavailable.'
            $ok = [IntPtr]::Zero
            $sent = [TwinPlayCinemaSaveDialog]::SendMessageTimeout($editHandle,0x000C,[IntPtr]::Zero,$Path,2,1200,[ref]$ok)
            Check-28 ($sent -ne [IntPtr]::Zero -and $ok -ne [IntPtr]::Zero) 'Save As filename did not accept WM_SETTEXT.'
        }
        $pattern = $null
        if ($save.TryGetCurrentPattern($invoke,[ref]$pattern)) { $pattern.Invoke() }
        else { Post-29 $Role $handle 0x0111 1 $save.Current.NativeWindowHandle }
    } elseif ($Path) {
        $null = Until {
            if ([TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title) -eq [IntPtr]::Zero) { return $true }
            if ([TwinPlayAcceptanceWindow]::SubmitFileDialog($handle,$Path)) { return $true }
            $automation = $uia::FromHandle($handle)
            $type = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::Edit)
            $field = $automation.FindAll($desc,$type) | Where-Object {
                $_.Current.AutomationId -in '1148','1001' -or $_.Current.Name -match '文件名|File name'
            } | Select-Object -First 1
            $accept = Control $automation '1'
            if ($field -and $accept) {
                $field.GetCurrentPattern($value).SetValue($Path)
                $accept.GetCurrentPattern($invoke).Invoke()
                $true
            }
        } "$Role can submit filename in $Title" 25
    } else {
        Post-29 $Role $handle 0x0010
    }
    $null = Until { [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title) -eq [IntPtr]::Zero } "$Role closed $Title"
}

function Select-Mode([string]$Role, [string]$Id) {
    $button = Widget-28 $Role $Id
    $pattern = $button.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
    $pattern.Select()
    if (!$pattern.Current.IsSelected) { throw "$Role $Id did not become selected." }
}

function Wait-CurrentRow([string]$Role, [int]$Slot) {
    $null = Until {
        $row = Row-28 $Role $Slot
        if ($row -and $row.Current.Name -like '*当前分集') { $row.Current.Name }
    } "$Role marks cinema row $Slot current"
}

function Cinema-Panel([string]$Role) {
    for ($attempt = 0; $attempt -lt 3 -and !(Present $Role EpisodeList); $attempt++) {
        Wake-29 $Role
        if (Present $Role EpisodeList) { break }
        if (Present $Role CloseSidebar) { CloseSidebar-28 $Role }
        ClickWidget $Role ShowEpisodes
        Start-Sleep -Milliseconds 300
    }
    Check-28 ((Widget-28 $Role EpisodeList).Current.Name -eq '共享分集表') "$Role has the shared list."
}

function Save-ViewingShot([string]$Role,[string]$Label,[switch]$Video) {
    $root = if ($Video) { WindowFor $Role } else { ChromeFor $Role }
    $handle = [IntPtr]$root.Current.NativeWindowHandle
    Check-28 ((WindowPid $handle) -eq (ProcessFor $Role).Id) "Wrong process for $Role screenshot."
    $null = ShotWindow $handle "$Role-$Label"
    "$Role-$Label.png"
}

function Episode-MenuAction([string]$Role, [int[]]$Slots, [string]$Id) {
    Cinema-Panel $Role
    for ($i=0; $i -lt $Slots.Length; $i++) {
        $row = Until { Row-28 $Role $Slots[$i] } "$Role row $($Slots[$i])"
        $item = $row.GetCurrentPattern($selection)
        if ($i -eq 0) { $item.Select() } else { $item.AddToSelection() }
    }
    $row.SetFocus()
    $chrome = [IntPtr](ChromeFor $Role).Current.NativeWindowHandle
    Post-29 $Role $chrome 0x0100 93 0x015D0001
    Post-29 $Role $chrome 0x0101 93 ([int]0xC15D0001)
    (Until { OwnedElement-28 $Role $Id } "$Role focused-row action $Id").GetCurrentPattern($invoke).Invoke()
}

function Shared-Access([string]$Role, [bool]$CanEdit) {
    Cinema-Panel $Role
    foreach ($id in 'OpenBilibili','ImportFiles','OpenPlaylist','PlaylistHistory','OrderPlaylist','ClearPlaylist') {
        $null = Until { (Widget-28 $Role $id).Current.IsEnabled -eq $CanEdit } "$Role $id access $CanEdit"
    }
}

function Toolbar-Identity([string]$Role) {
    $names = @('OpenBilibili','ImportFiles','OpenPlaylist','SavePlaylist','PlaylistHistory','OrderPlaylist','ClearPlaylist')
    foreach ($id in $names) {
        $button = (Widget-28 $Role $id).Current
        $bounds = $button.BoundingRectangle
        [ordered]@{id=$id; name=$button.Name; tooltip=$button.HelpText; x=$bounds.X; y=$bounds.Y
            width=$bounds.Width; height=$bounds.Height}
    }
}

function Change-Mode([string]$Id) {
    Open-29 host ShowMembers $Id
    Select-Mode host $Id
}

function Wait-RoleMode([string]$Role, [string]$Name) {
    Open-29 $Role ShowMembers RoomModeLabel
    $null = Until { (Widget-28 $Role RoomModeLabel).Current.Name -eq $Name } "$Role in $Name"
}

function Clear-Current([string]$Role, [string]$Button, [bool]$Confirm) {
    RoomAction30 $Role $Button
    $id = if ($Confirm) { 'ConfirmCinemaClear' } else { 'CancelCinemaClear' }
    (Until { OwnedElement-28 $Role $id } "$Role $id").GetCurrentPattern($invoke).Invoke()
    $null = Until { !(OwnedElement-28 $Role $id) } "$Role close confirmation"
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    try {
        Open-29 host ShowMembers CreateRoom
        $toggle = (Widget-28 host CreateDefaultControl).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
        Check-28 ($toggle.Current.ToggleState -eq [Windows.Automation.ToggleState]::Off) 'New room default must start off.'
        if ($Case -eq 'DefaultOn') { $toggle.Toggle() }
        Select-Mode host CreateCinemaMode
        Submit31 host
        $number = RoomNumber31
        Submit31 guest $number
        $null = Widget-28 guest ExitRoom
        Submit31 observer $number
        $null = Widget-28 observer ExitRoom
        $null = Until { (Widget-28 host RoomSummary).Current.Name -eq '3 人' } 'three room members'

        $script:windowHandles = @{}
        foreach ($role in $Roles) { $script:windowHandles[$role] = [IntPtr](Until { WindowFor $role } "$role owner").Current.NativeWindowHandle }

        Shared-Access guest ($Case -eq 'DefaultOn')
        Shared-Access observer ($Case -eq 'DefaultOn')
        Change-Mode RoomFreeMode
        Wait-RoleMode guest '自由同看'
        ExpectSlots-28 guest @('Series B - E02.mp4','Series B - E02.mp4','Series B - E02.mp4','_')
        Open-29 host ShowEpisodes EpisodeList
        $freeBar = @(Toolbar-Identity host)
        $freeShot = Save-ViewingShot host 'free-episodes'
        $null = Until { Log-28 host 'PLAYER_OPENED slot=1 ' } 'host decodes its free local video'
        Seek30 host 12
        AssertRoomPosition30 host 12

        Change-Mode RoomCinemaMode
        Shared-Access guest ($Case -eq 'DefaultOn')
        Shared-Access observer ($Case -eq 'DefaultOn')
        if ($Case -eq 'DefaultOn') { Permission30 $false -Member observer -SkipGuestWindow }
        else { Permission30 $true -Member guest -SkipGuestWindow }
        Shared-Access guest $true
        Shared-Access observer $false
        Cinema-Panel host
        $cinemaBar = @(Toolbar-Identity host)
        Check-28 (($freeBar | ConvertTo-Json -Compress) -ceq ($cinemaBar | ConvertTo-Json -Compress)) 'Seven icons differ in names, tooltips, or geometry.'
        $sharedShot = Save-ViewingShot host 'cinema-episodes'
        $followerShot = Save-ViewingShot observer 'follower-episodes'
        Check-28 (@(Rows-28 host).Count -eq 5 -and (Row-28 host 5).Current.Name -like '*空位*') 'Trailing gap lost.'
        Check-28 ((Row-28 guest 1).Current.Name -like '*待补片*' -and (Row-28 guest 3).Current.Name -like '*待补片*') 'Host local files became guest file bindings.'
        $null = Until { Log-28 host 'PLAYER_OPENED slot=1 .*target=12\.000 playing=False' } 'host reopens its inherited file at paused 12s'
        Record-28 'Free and cinema share seven controls. The host inherits local playback and five slots with trailing gaps.' @{
            free=$freeShot; cinema=$sharedShot; follower=$followerShot; toolbar=$cinemaBar; paused=12; default=$Case
        }

        foreach ($role in 'guest','observer') {
            CloseSidebar-28 $role
            $null = Until { (Widget-28 $role MediaMessage).Current.Name -like '*共享分集第 1 格*' } "$role sees an unbound local slot"
            RoomAction30 $role ChooseMissingVideo
            NativeDialog-29 $role '为第 1 集选择本地视频' $episodeOne
            $null = Until { Log-28 $role 'PLAYER_OPENED slot=1 .*target=12\.000 playing=False' } "$role binds and decodes its own local file at 12s"
        }
        Record-28 'A follower can fill a local slot while shared edit controls remain disabled'

        foreach ($role in $Roles) { AssertRoomPosition30 $role 12 }
        RoomAction30 host TogglePlay
        $null = Until { (Position observer) -gt 12.15 } 'both bound and playing'
        $opened = @{}
        foreach ($role in $Roles) { $opened[$role] = @(Log-28 $role 'PLAYER_OPENED slot=').Count }
        Episode-MenuAction host @(1,2) MoveEpisodeDown
        foreach ($role in $Roles) {
            Cinema-Panel $role
            Wait-CurrentRow $role 2
            Check-28 (@(Log-28 $role 'PLAYER_OPENED slot=').Count -eq $opened[$role]) "$role reopened the current media across reorder."
        }
        Check-28 ((Position observer) -gt 12) 'Reorder reset the playing clock.'
        Record-28 'Reordering multiple rows moves the current identity and keeps all Vlc instances' @{
            screenshot=(Save-ViewingShot host 'reordered'); video=(Save-ViewingShot observer 'decoding' -Video); opens=$opened
        }

        RoomAction30 host TogglePlay
        Seek30 host 15
        AssertRoomPosition30 observer 15
        Change-Mode RoomShortMode
        Wait-RoleMode guest '短视频'
        Check-28 (!(Present guest ShowEpisodes)) 'Short mode still exposes long-video episodes.'
        Change-Mode RoomCinemaMode
        foreach ($role in $Roles) {
            Cinema-Panel $role
            Wait-CurrentRow $role 2
            AssertRoomPosition30 $role 15
        }
        $null = Until { Log-28 observer 'PLAYER_OPENED slot=2 .*target=15\.000 playing=False' } 'observer restores its shared binding after short'
        Record-28 'Cinema to short and back restores shared table, private bindings, pause and 15 seconds'

        Change-Mode RoomFreeMode
        Open-29 guest ShowEpisodes EpisodeList
        $null = Until { (Widget-28 guest EpisodeList).Current.Name -eq '本机分集表' } 'guest personal table restored'
        $null = Until { Log-28 guest 'PLAYER_OPENED slot=2 .*target=15\.000 playing=False' } 'free uses slot 2 of the guest personal table'
        $null = Until { (Widget-28 guest MediaName).Current.Name -like '*E02*' } 'guest uses the distinct personal file'
        ExpectSlots-28 guest @('Series B - E02.mp4','Series B - E02.mp4','Series B - E02.mp4','_')
        Change-Mode RoomCinemaMode
        foreach ($role in $Roles) { Cinema-Panel $role }
        Check-28 ((Row-28 guest 1).Current.Name -like '*待补片*') 'Old shared local binding leaked into fresh cinema.'
        Check-28 ((Row-28 host 2).Current.Name -like '*空位*' -and (Row-28 host 3).Current.Name -like '*E03*' -and
            (Row-28 host 5).Current.Name -like '*空位*') 'Fresh cinema did not restore host personal order and tail.'
        $null = Until { Log-28 host 'HOST_PLAYBACK mode Cinema .*playing=False position=15\.000 slot=2 ' } 'fresh cinema retains the clock even at an empty host slot'
        Record-28 'Free to cinema reseeds from the unchanged host personal table, including an empty current slot'

        RoomAction30 host PreviousEpisode
        foreach ($role in $Roles) { Wait-CurrentRow $role 1 }
        Episode-MenuAction host @(1) ClearEpisode
        $cancel = Until { OwnedElement-28 host CancelCinemaClear } 'current entry confirmation'
        $walker = [Windows.Automation.TreeWalker]::RawViewWalker
        $dialog = $walker.GetParent($cancel)
        while ($dialog -and $dialog.Current.NativeWindowHandle -eq 0) { $dialog = $walker.GetParent($dialog) }
        if ($dialog -and (WindowPid ([IntPtr]$dialog.Current.NativeWindowHandle)) -eq (ProcessFor host).Id) {
            $null = ShotWindow ([IntPtr]$dialog.Current.NativeWindowHandle) 'host-confirm'
        }
        $cancel.GetCurrentPattern($invoke).Invoke()
        Wait-CurrentRow host 1
        Episode-MenuAction host @(1) ClearEpisode
        (Until { OwnedElement-28 host ConfirmCinemaClear } 'approve current removal').GetCurrentPattern($invoke).Invoke()
        foreach ($role in $Roles) { Wait-CurrentRow $role 3 }
        $null = Until { Log-28 host 'PLAYER_OPENED slot=3 .*target=0\.000 playing=False' } 'next populated row starts at zero, with the paused clock'
        Record-28 'Current confirmation cancels safely; accepting skips the blank row and starts next at zero' @{
            screenshot='host-confirm.png'; nextSlot=3; paused=$true
        }

        Clear-Current guest ClearPlaylist $true
        foreach ($role in $Roles) {
            $null = Until { (Widget-28 $role MediaMessage).Current.Name -eq '分集已播完' } "$role shows completed"
        }
        Record-28 'Authorized guest clears the shared table after confirmation' @{
            completed=(Save-ViewingShot guest 'finished')
        }

        Change-Mode RoomFreeMode
        Check-28 ((RoomNumber31 -OpenPanel) -eq $number) 'Mode switch changed the room number.'
        ExpectSlots-28 host @('Series A - E01.mp4','_','Series A - E03.mp4','_','_')
        ExpectSlots-28 guest @('Series B - E02.mp4','Series B - E02.mp4','Series B - E02.mp4','_')
        Record-28 'Both personal lists and the eight-digit room survive shared changes'

        if ($Case -eq 'DefaultOn') {
            Change-Mode RoomCinemaMode
            Cinema-Panel host
            RoomAction30 host ImportFiles
            NativeDialog-29 host '批量选入视频（替换共享分集表）' ('"{0}" "{1}"' -f $episodeThree,$episodeOne)
            $null = Until {
                @(Rows-28 host).Count -eq 2 -and (Row-28 host 1).Current.Name -like '*E01*' -and
                    (Row-28 host 2).Current.Name -like '*E03*'
            } 'batch import sorts the selected filenames naturally'
            Wait-CurrentRow host 2
            RoomAction30 host PlaylistHistory
            (Until { OwnedElement-28 host RestorePlaylist1 } 'cinema history recovery').GetCurrentPattern($invoke).Invoke()
            $null = Until { (Row-28 host 5).Current.Name -like '*空位*' } 'history restores trailing blanks'
            Wait-CurrentRow host 3
            RoomAction30 host OrderPlaylist
            Wait-CurrentRow host 2
            Check-28 ((Row-28 host 5).Current.Name -like '*空位*') 'Automatic organization clipped the table tail.'
            Record-28 'Native multi-file import, history recovery and automatic ordering preserve the active entry' @{
                screenshot=(Save-ViewingShot host 'auto-organized')
            }
        }
    } finally {
        if ($script:relay -and !$script:relay.HasExited) {
            $script:relay.Kill()
            $null = $script:relay.WaitForExit(5000)
        }
    }
}
