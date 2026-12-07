. (Join-Path $PSScriptRoot 'Test-ShortViewing.ps1')

function Open-ShortcutSettings {
    Open-29 host ShowMore ShortcutSettings
    ClickWidget host ShortcutSettings
    Widget-28 host ShortcutShortNext1
}

function Read-ShortcutSlots {
    $actions = 'ShortNext','PlayPause','SeekBack','SeekForward','SkipIntro','Fullscreen',
        'PreviousEpisode','NextEpisode','Mute','VolumeDown','VolumeUp','Chat'
    $buttons = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::Button)
    $slots = @( (ChromeFor host).FindAll($desc,$buttons) | Where-Object {
        $_.Current.AutomationId -cmatch '^Shortcut[A-Za-z]+[12]$'
    } )
    Check-28 ($slots.Count -eq 24) "Expected 24 shortcut slots, found $($slots.Count)."
    foreach ($action in $actions) {
        foreach ($index in 1,2) {
            $id = "Shortcut$action$index"
            $slot = @($slots | Where-Object { $_.Current.AutomationId -eq $id })
            Check-28 ($slot.Count -eq 1 -and $slot[0].Current.Name -ne '') "$id must have one accessible slot."
            [ordered]@{ id=$id; name=$slot[0].Current.Name }
        }
    }
}

function Record-ShortcutSettings([string]$Label) {
    $null = Open-ShortcutSettings
    $slots = @(Read-ShortcutSlots)
    $shot = Save-ShortShot host $Label
    ClickWidget host CloseMore
    $null = Until { !(Present host ShortcutShortNext1) } 'shortcut settings close'
    Record-28 $Label @{ slots=$slots; screenshot=$shot }
    $slots
}

function Set-TestShortcut([int]$Slot, [int]$VirtualKey, [int]$ScanCode, [string]$Label) {
    $id = "ShortcutShortNext$Slot"
    $button = Widget-28 host $id
    $button.SetFocus()
    $button.GetCurrentPattern($invoke).Invoke()
    $target = [IntPtr](ChromeFor host).Current.NativeWindowHandle
    Post-29 host $target 0x0100 $VirtualKey (($ScanCode -shl 16) -bor 1)
    Post-29 host $target 0x0101 $VirtualKey (([int]0xC0000000) -bor ($ScanCode -shl 16) -bor 1)
    $null = Until { (Widget-28 host $id).Current.Name.EndsWith($Label) } "$id captured $Label" 6
}

function Test-Preview28Scenario {
    $defaults = @(Record-ShortcutSettings 'shortcuts-default')
    Check-28 ($defaults[0].name.EndsWith([string][char]0x2193) -and $defaults[1].name.EndsWith('PageDown')) 'Expected both default swipe bindings.'

    $null = Open-ShortcutSettings
    Set-TestShortcut 1 0x47 0x22 G
    Set-TestShortcut 2 0x53 0x1F S
    Record-28 'Both slots accept changes from window-targeted key messages' @{ first='G'; second='S' }
    ClickWidget host CloseMore
    Stop-Preview28Role host
    $saved = Get-Content -LiteralPath (Join-Path $OutputDirectory 'profiles/host/shortcuts/player-shortcuts.txt')
    Check-28 ('ShortNext=G,S' -in $saved) 'Both player-edited bindings should be saved on disk.'
    Start-Preview28Role host
    $reopened = @(Record-ShortcutSettings 'shortcuts-reopened-with-isolated-settings')
    Check-28 ($reopened[0].name.EndsWith('G') -and $reopened[1].name.EndsWith('S')) 'Both saved bindings should reload from the isolated profile.'

    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $relay = Start-Directory31
    try {
        Open-29 host ShowMembers CreateShortMode
        Radio-Short host CreateShortMode
        Submit31 host
        $null = RoomNumber31
        $next = Widget-28 host ShortNext
        Check-28 ($next.Current.HelpText.EndsWith('G / S')) 'The next-work tooltip should show both new keys.'
        Record-28 'The short-video action shows the saved tooltip after restart' $next.Current.HelpText
    } finally {
        if ($relay -and !$relay.HasExited) {
            $relay.Kill()
            $null = $relay.WaitForExit(5000)
        }
    }
}
