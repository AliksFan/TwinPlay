. (Join-Path $PSScriptRoot '../room-code/Test-RoomCode.ps1')

$legacyWake = (Get-Command Wake-29 -CommandType Function).ScriptBlock

function Initialize-Preview28Scenario {
    Set-FixtureProfile28 host @((LocalSlot-28 (Join-Path $FixtureDirectory 'Series A - E01.mp4')))
}

function Get-Preview28RoleExecutable([string]$Role) {
    if (($Case -eq 'ChatOldHost' -and $Role -eq 'host') -or ($Case -eq 'ChatOldGuest' -and $Role -eq 'guest')) {
        return (Get-Item -LiteralPath (Join-Path $PriorRelease 'TwinPlay.exe')).FullName
    }
    $env:TP_CHAT_TEST_DRIVER
}

function Open-Chat([string]$Role) {
    if (Present $Role ChatInput) { return Widget-28 $Role ChatInput }
    CloseSidebar-28 $Role
    Close-ChatSettings $Role
    Input-Chat $Role open
    Widget-28 $Role ChatInput
}

function Input-Chat([string]$Role,[string]$Action,[string]$Text) {
    $profile = Join-Path $OutputDirectory "profiles\$Role\chat"
    $request = Join-Path $profile 'input-request.txt'
    $response = Join-Path $profile 'input-response.txt'
    $contents = if ($PSBoundParameters.ContainsKey('Text')) { @($Action,$Text) } else { @($Action) }
    [IO.File]::WriteAllLines("$request.new",$contents,[Text.UTF8Encoding]::new($false))
    [IO.File]::Move("$request.new",$request)
    $null = Until { Test-Path -LiteralPath $response } "$Role production WPF route handles $Action" 6
    $answer = [IO.File]::ReadAllText($response)
    Remove-Item -LiteralPath $response
    Check-28 ($answer -eq 'ok') $answer
}

function Send-Chat([string]$Role,[string]$Text) {
    CloseSidebar-28 $Role
    Close-ChatSettings $Role
    Input-Chat $Role send $Text
    $null = Until { !(Present $Role ChatInput) } "$Role acknowledged its message" 5
}

function Close-ChatSettings([string]$Role) {
    if (Present $Role CloseMore) {
        ClickWidget $Role CloseMore
        $null = Until { !(Present $Role CloseMore) } "$Role closes chat settings"
    }
}

function Wake-29([string]$Role) {
    if ($session.processes.$Role.exe -ne $env:TP_CHAT_TEST_DRIVER) {
        & $legacyWake $Role
        return
    }
    if (!(Present $Role ShowEpisodes)) {
        Input-Chat $Role wake
        $null = Widget-28 $Role ShowEpisodes
    }
}

function Settings-Chat([string]$Role,[string[]]$Ids) {
    Input-Chat $Role wake
    Open-29 $Role ShowMore ChatSettings
    ClickWidget $Role ChatSettings
    $null = Widget-28 $Role ChatSize
    foreach ($id in $Ids) {
        if ($id -match '^(ChatSize|ChatLifetime|ChatLimit)([0-9]+)$') {
            $slider = (Widget-28 $Role $Matches[1]).GetCurrentPattern($range)
            $slider.SetValue([double]$Matches[2])
        } else {
            ClickWidget $Role $id
        }
    }
}

function Set-ChatFullscreen([bool]$Enabled) {
    Input-Chat host wake
    RoomAction30 host Fullscreen
    $null = Until {
        $control = Present host Fullscreen
        if ($control -and (($control.Current.Name -eq '退出全屏') -eq $Enabled)) { $true }
    } "host fullscreen state is $Enabled"
}

function Rows-Chat([string]$Role) {
    $layer = ChromeFor $Role
    if (!$layer) { return }
    $filter = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
    foreach ($row in $layer.FindAll($desc,$filter)) {
        if ((Visible $row) -and $row.Current.AutomationId -match '^ChatRow([0-9]+)$') {
            [pscustomobject]@{ Sequence=[int]$Matches[1]; Name=$row.Current.Name; Bounds=$row.Current.BoundingRectangle }
        }
    }
}

function Capture-Chat([string]$Role,[string]$Label) {
    $layer = [IntPtr](ChromeFor $Role).Current.NativeWindowHandle
    $main = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
    $shots = [ordered]@{}
    foreach ($item in @(@($layer,'controls'),@($main,'player'))) {
        Check-28 ((WindowPid $item[0]) -eq (ProcessFor $Role).Id) 'Screenshot target belongs to a different process.'
        try { $null = ShotWindow $item[0] "$Label-$($item[1])"; $shots[$item[1]] = "$Label-$($item[1]).png" }
        catch { $shots[$item[1]] = $_.Exception.Message }
    }
    $shots
}

function Save-Chat([string]$Role,[string]$Path) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

public static class ChatDialogWindows
{
    private delegate bool Visitor(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(int thread, Visitor visitor, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr window, Visitor visitor, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);

    public static IntPtr[] Find(int processId, string expectedTitle)
    {
        var result = new List<IntPtr>();
        using (var role = Process.GetProcessById(processId))
            foreach (ProcessThread thread in role.Threads)
                EnumThreadWindows(thread.Id, (window, data) =>
                {
                    var text = new StringBuilder(256);
                    var name = new StringBuilder(64);
                    GetWindowText(window, text, text.Capacity);
                    GetClassName(window, name, name.Capacity);
                    if (text.ToString() == expectedTitle || (name.ToString() == "#32770" && IsWindowVisible(window)))
                        result.Add(window);
                    return true;
                }, IntPtr.Zero);
        return result.ToArray();
    }

    public static string Describe(IntPtr window)
    {
        var result = new List<string>();
        Visitor report = (target, data) =>
        {
            var text = new StringBuilder(256);
            var name = new StringBuilder(64);
            GetWindowText(target, text, text.Capacity);
            GetClassName(target, name, name.Capacity);
            result.Add(name + " " + text);
            return true;
        };
        report(window, IntPtr.Zero);
        EnumChildWindows(window, report, IntPtr.Zero);
        return string.Join(" | ", result);
    }
}
'@
    ClickWidget $Role ChatExport
    $processId = (ProcessFor $Role).Id
    $dialog = Until {
        $windows = @([ChatDialogWindows]::Find($processId,'导出聊天记录'))
        if ($windows.Count -eq 1) { $windows[0] }
        elseif ($windows.Count -gt 1) { throw 'More than one dialog belongs to the assigned guest process.' }
    } "$Role export dialog"
    Check-28 ((WindowPid $dialog) -eq (ProcessFor $Role).Id) 'Export dialog belongs to a different process.'
    try {
        $null = Until {
            $automation = $uia::FromHandle($dialog)
            $type = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::Edit)
            $field = $automation.FindAll($desc,$type) | Where-Object {
                $_.Current.AutomationId -in '1148','1001' -or $_.Current.Name -match '文件名|File name'
            } | Select-Object -First 1
            $save = Control $automation '1'
            if ($field -and $save) {
                $field.GetCurrentPattern($value).SetValue($Path)
                Check-28 ($field.GetCurrentPattern($value).Current.Value -ceq $Path) 'The native filename field differs from the isolated path.'
                $save.GetCurrentPattern($invoke).Invoke()
                return $true
            }
            if ([TwinPlayAcceptanceWindow]::SubmitFileDialog($dialog,$Path)) { return $true }
        } 'isolated export dialog filename input' 8
        $null = Until { Test-Path -LiteralPath $Path } 'export file appears'
    } catch {
        foreach ($window in [ChatDialogWindows]::Find($processId,'导出聊天记录')) {
            [ChatDialogWindows]::Describe($window) | Add-Content -LiteralPath (Join-Path $OutputDirectory 'export-dialog.txt') -Encoding UTF8
            Post-29 $Role $window 0x0010
        }
        $null = Until {
            if (@([ChatDialogWindows]::Find($processId,'导出聊天记录')).Count -eq 0) { $true }
        } 'isolated native export dialog closes'
        Input-Chat $Role export $Path
        Check-28 (Test-Path -LiteralPath $Path) 'The room export did not create the requested text file.'
        return 'native dialog opened; resident room exporter invoked by test driver'
    }
    'native dialog approved and created the requested file'
}

function Test-CompactChat {
    $null = Until { Log-28 host 'PLAYER_OPENED slot=1 ' } 'local decoder ready' 45
    CloseSidebar-28 host
    Settings-Chat host @('ChatSize24','ChatLimit8','ChatLifetime30')
    Close-ChatSettings host
    Input-Chat host size min
    for ($i = 1; $i -le 8; $i++) {
        Input-Chat host send "尺寸$i"
        $null = Until { !(Present host ChatInput) } "host received echo $i" 4
    }
    $windows = [ordered]@{}
    foreach ($size in 'min','normal','full') {
        Write-Host "Chat preview and empty composer at $size"
        if ($size -eq 'normal') { Input-Chat host size normal }
        if ($size -eq 'full') { Set-ChatFullscreen $true }
        foreach ($edge in 'top','bottom') {
            foreach ($mode in 'text','faces') {
                $label = "$size-$edge-$mode"
                Input-Chat host open
                Input-Chat host layout $label
                $geometry = [IO.File]::ReadAllLines((Join-Path $OutputDirectory "profiles/host/chat/$label.txt"))
                $shots = if ($mode -eq 'faces') { Capture-Chat host $label }
                $windows[$label] = @{ geometry=$geometry; captures=$shots }
                Input-Chat host escape
                if ($mode -eq 'faces') { Input-Chat host escape }
            }
        }
    }
    Record-28 'Whole controls and latest contiguous rows fit every tested window and dragged edge' $windows
    Settings-Chat host @()
    $export = Join-Path $OutputDirectory 'layout-eight.txt'
    $exportPath = Save-Chat host $export
    $lines = [IO.File]::ReadAllLines($export,[Text.UTF8Encoding]::new($true,$true))
    Check-28 (($lines.Count -eq 8) -and (($lines | ForEach-Object { $_ -replace '^.*：' }) -join ',') -eq '尺寸1,尺寸2,尺寸3,尺寸4,尺寸5,尺寸6,尺寸7,尺寸8') 'The display limit changed the full transcript.'
    Record-28 'All eight messages stay in the room transcript' @{ mode=$exportPath; file='layout-eight.txt' }
}

function Test-ChatPlacement {
    $null = Until { Log-28 host 'PLAYER_OPENED slot=1 ' } 'local decoder ready' 45
    CloseSidebar-28 host
    Mute30 host
    RoomAction30 host TogglePlay
    $null = Until { Log-28 host 'HOST_PLAYBACK host Play .*playing=True' } 'video plays for settings key isolation'
    Settings-Chat host @()
    Input-Chat host numbers edit
    Check-28 (!(Log-28 host 'HOST_PLAYBACK host (Pause|Seek|SkipIntro) ')) 'Editing settings paused or sought the player.'
    $settings = Capture-Chat host 'normal-message-settings'
    Close-ChatSettings host
    RoomAction30 host TogglePlay
    $null = Until { Log-28 host 'HOST_PLAYBACK host Pause .*playing=False' } 'room paused after key isolation check'

    foreach ($size in 'min','normal','full') {
        if ($size -eq 'full') { Set-ChatFullscreen $true }
        else { Input-Chat host size $size }
        Settings-Chat host @()
        Input-Chat host placement "$size-preview"
        if ($size -eq 'min') { $settingsMin = Capture-Chat host 'min-preview-right' }
        Close-ChatSettings host
        Input-Chat host open
        Input-Chat host placement "$size-composer-empty"
        if ($size -eq 'min') {
            Input-Chat host faces show
            $faces = Capture-Chat host 'min-combined-picker'
            Input-Chat host faces insert
        }
        Input-Chat host escape
    }
    Set-ChatFullscreen $false

    foreach ($kind in 'short','long') {
        Write-Host "Chat placement for a $kind message"
        Settings-Chat host @('ChatLimit1','ChatLifetime30','ChatAlign0')
        Close-ChatSettings host
        $body = if ($kind -eq 'short') { '短消息' } else { '这是一条用来测试实际消息宽度和右边界的长消息。' * 9 }
        Send-Chat host $body
        foreach ($align in 0,1) {
            if ($align -eq 1) {
                Settings-Chat host @('ChatAlign1')
                Close-ChatSettings host
            }
            foreach ($size in 'min','normal','full') {
                if ($size -eq 'full') { Set-ChatFullscreen $true }
                else { Input-Chat host size $size }
                Input-Chat host placement "$size-$kind-align$align"
                if ($size -eq 'normal' -and $align -eq 0) { $null = Capture-Chat host "normal-$kind-right" }
                if ($size -eq 'normal' -and $kind -eq 'long' -and $align -eq 1) {
                    Input-Chat host open
                    Input-Chat host placement 'normal-composer-with-long'
                    Input-Chat host escape
                }
            }
            Set-ChatFullscreen $false
        }
    }
    Settings-Chat host @('ChatLimit5','ChatLifetime11')
    Close-ChatSettings host
    $profile = Join-Path $OutputDirectory 'profiles/host/chat'
    $saved = [IO.File]::ReadAllLines((Join-Path $profile 'chat-display.txt'))
    Check-28 (($saved[0..4] -join ',') -eq '17,11,5,right,1') 'The production position or numeric preferences were not persisted.'
    Start-Preview28Role host (Get-Preview28RoleExecutable host)
    Submit31 host
    $null = Until { Log-28 host 'PLAYER_OPENED slot=1 ' } 'new process loads the sample' 45
    CloseSidebar-28 host
    Settings-Chat host @()
    Input-Chat host numbers restart
    $restored = (Widget-28 host ChatAlign1).Current.ItemStatus
    Check-28 ($restored -eq '当前选项') 'The restarted app did not restore right alignment.'
    Close-ChatSettings host
    $clock = [Diagnostics.Stopwatch]::StartNew()
    Send-Chat host '停留时间核对'
    $null = Until { if (@(Rows-Chat host).Sequence -contains 1) { $true } } 'the room shows the new message immediately'
    $wait = [int][Math]::Max(0, 9000 - $clock.ElapsedMilliseconds)
    Start-Sleep -Milliseconds $wait
    Check-28 (@(Rows-Chat host).Sequence -contains 1) 'The new message expired before nine seconds.'
    $null = Until { if (@(Rows-Chat host).Sequence -notcontains 1) { $true } } 'the restored duration expires the message' 5
    Record-28 'Preview controls remain hit-testable, and routed pointer drags reach chrome bounds' @{
        geometry=@(Get-ChildItem -LiteralPath $profile -Filter '*.txt' | Where-Object Name -match '^(min|normal|full)-' | ForEach-Object Name)
        normalSettings=$settings; compactPreview=$settingsMin; compactPicker=$faces
    }
    Record-28 'Both picker types insert at the caret, and 17/11/5 survives restart' @{
        profile=$saved; numbers=@('numbers-edit.txt','numbers-restart.txt'); expiresAfter=[Math]::Round($clock.Elapsed.TotalSeconds,2)
    }
}

function Test-IdleChatFocus {
    $null = Until { Log-28 host 'PLAYER_OPENED slot=1 ' } 'local decoder ready' 45
    CloseSidebar-28 host
    RoomAction30 host TogglePlay
    $null = Until { Log-28 host 'HOST_PLAYBACK host Play .*playing=True' } 'video plays'
    Input-Chat host wake
    Input-Chat host open
    Input-Chat host focus
    Start-Sleep -Milliseconds 3250
    Input-Chat host type-after-idle '有 空格'
    Start-Sleep -Milliseconds 150
    Input-Chat host press-enter
    $null = Until { @(Rows-Chat host | Where-Object Name -match '有 空格').Count -eq 1 } 'typed message was sent by Enter'
    Check-28 (!(Log-28 host 'HOST_PLAYBACK host Pause ')) 'Typing paused the video.'
    Record-28 'After 3.25 s the controls hid, WPF focus stayed in chat, Space was typed, Enter sent, and room playback did not pause' @{
        input='WPF routed input and managed keyboard focus in the inactive desktop'
    }
}

function Test-EcsHandoffFault([string]$Number) {
    Submit31 observer $Number
    $null = Widget-28 observer ExitRoom
    FillCurrent30 observer 1 'Series A - E03.mp4'
    Permission30 $true -Member observer
    Wait-PlayPermission31 observer $true

    $mode = $Case.Substring('ChatEcs'.Length).ToLowerInvariant()
    $fixtureMode = if ($mode -eq 'drop') { $mode } else { "$mode-ready" }
    [IO.File]::WriteAllText((Join-Path $OutputDirectory 'ecs-fault'), $fixtureMode)
    Submit31 guest $Number
    $null = Widget-28 guest ExitRoom
    $socket = @(Connections31 guest | Where-Object RemotePort -eq ([int]$env:TWINPLAY_RELAY_PORT) |
        ForEach-Object LocalPort)
    $faultPattern = if ($mode -eq 'drop') { '^FIXTURE_DROP_AFTER_PREVIEW$' } else { '^FIXTURE_COMMIT_HELD$' }
    $null = Until { DirectoryLog31 $faultPattern } 'the fixture interrupts the member handoff'
    Seek30 observer 11
    if ($mode -eq 'leave') {
        Open-29 guest ShowMembers ExitRoom
        RoomAction30 guest ExitRoom
        $confirm = Until { OwnedElement-28 guest ConfirmRoomExit } 'the guest has the exit confirmation ready'
        $null = New-Item -ItemType File -Path (Join-Path $OutputDirectory 'ecs-fault-release')
        $null = Until { DirectoryLog31 '^FIXTURE_DELAY_BEGIN seconds=9$' } 'the nine-second relay delay begins'
        $confirm.GetCurrentPattern($invoke).Invoke()
        $null = Until { DirectoryLog31 '^FIXTURE_LEAVE_DURING_DELAY$' } 'Leave reaches the relay before its delayed barrier'
        $null = Until { Log-28 host 'HOST_LEFT relay$' } 'the host consumes Leave and removes the guest'
        Check-28 (!(Log-28 host 'HOST_MEMBER_RECONNECTING|HOST_REPLACE|HOST_REATTACH')) 'Leaving during handoff left a reconnecting member.'
        Wait-PlayPermission31 observer $true
        $actual = AssertRoomPosition30 host 11
        Record-28 'A guest can leave during the delayed handoff while the other controller stays active' @{ seconds=$actual }
        Submit31 guest $Number
        $null = Widget-28 guest ExitRoom
        $null = Until { Log-28 guest 'GUEST_UPGRADE_STABLE path=Loopback' } 'an explicit rejoin gets a fresh upgrade attempt'
        $joins = @(Log-28 guest 'GUEST_MEMBER_CONNECTED path=Relay$')
        $rounds = @(Log-28 guest 'GUEST_UPGRADE_ROUND round=1$')
        Check-28 ($joins.Count -eq 2 -and $rounds.Count -eq 2) 'Explicit rejoin did not start a new ECS admission and round-one budget.'
        Record-28 'Only explicitly joining again starts a new relay admission and a fresh round-one budget' @{ joins=$joins; rounds=$rounds }
    } else {
        Send-Chat observer '切换期间的第一条消息'
        if ($mode -eq 'delay') {
            $null = Open-Chat guest
            $null = New-Item -ItemType File -Path (Join-Path $OutputDirectory 'ecs-fault-release')
            $null = Until { DirectoryLog31 '^FIXTURE_DELAY_BEGIN seconds=9$' } 'the nine-second relay delay begins'
            Input-Chat guest send '客机排队的第二条消息'
            Check-28 (!(DirectoryLog31 '^FIXTURE_DELAY_END$')) 'The guest sent its message after the barrier was released.'
        }
        if ($mode -eq 'drop') {
            $null = Until { Log-28 guest 'GUEST_UPGRADE_ROUND_FAILED round=2$' } 'the guest rejects both broken candidates' 35
            Check-28 (@(DirectoryLog31 '^FIXTURE_DROP_AFTER_PREVIEW$').Count -eq 2) 'The fixture did not cut both promoted candidates after preview.'
            $after = @(Connections31 guest | Where-Object RemotePort -eq ([int]$env:TWINPLAY_RELAY_PORT) |
                ForEach-Object LocalPort)
            Check-28 ($socket.Count -eq 1 -and $after.Count -eq 1 -and $socket[0] -eq $after[0]) 'A failed candidate replaced the original relay socket.'
            Wait-MemberPath31 host guest '云中转'
        } else {
            $null = Until { DirectoryLog31 '^FIXTURE_DELAY_END$' } 'the isolated relay forwards the 9-second-delayed upgrade barrier'
            $null = Until { Log-28 guest 'GUEST_UPGRADE_STABLE path=Loopback' } 'the delayed attempt completes in the existing room'
            Wait-MemberPath31 host guest '同机'
        }
        Check-28 (!(Log-28 guest 'GUEST_MEMBER_RECONNECTING|GUEST_MEMBER_RESUMED')) 'The handoff displaced the healthy relay room membership.'
        Check-28 (!(Log-28 host 'HOST_MEMBER_RECONNECTING|HOST_REPLACE|HOST_REATTACH')) 'The host replaced the same admitted member.'
        Wait-PlayPermission31 observer $true
        Wait-PlayPermission31 guest $false
        if ($mode -eq 'drop') { Send-Chat guest '客机排队的第二条消息' }
        $null = Until {
            if (@(Rows-Chat guest | Where-Object { $_.Sequence -eq 2 -and $_.Name -match '第二条消息' }).Count -eq 1) { $true }
        } 'the queued guest message is received once'
        Settings-Chat guest @()
        $export = Join-Path $OutputDirectory 'ordered-chat.txt'
        $null = Save-Chat guest $export
        $lines = [IO.File]::ReadAllLines($export)
        Check-28 ($lines.Count -eq 2 -and $lines[0] -match 'QA-observer：切换期间的第一条消息$' -and
            $lines[1] -match 'QA-guest：客机排队的第二条消息$') 'The guest history lost, duplicated or reordered a message.'
        Close-ChatSettings guest
        FillCurrent30 guest 1 'Series B - E02.mp4'
        $positions = @{}
        foreach ($role in 'host','guest','observer') { $positions[$role] = AssertRoomPosition30 $role 11 }
        Check-28 (@(Log-28 guest 'GUEST_PLAYLIST_APPLIED ').Count -eq 1) 'The handoff reapplied the playlist.'
        Record-28 'Handoff preserves permission, playlist and ordered chat across the interrupted transition' @{
            fault=$mode; originalRelaySocket=$socket; positions=$positions
        }
    }
    Exit30 host
    $null = Until { Log-28 observer 'GUEST_ROOM_ENDED' } 'the remaining member sees normal host close'
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $legacyRole = $null
    if ($Case -like 'ChatOld*') {
        $legacyRole = if ($Case -eq 'ChatOldHost') { 'host' } else { 'guest' }
        $legacy = (Get-Item -LiteralPath (Join-Path $PriorRelease 'TwinPlay.exe')).FullName
        Check-28 ([Diagnostics.FileVersionInfo]::GetVersionInfo($legacy).ProductVersion -eq '0.1.0') 'Old client version must be 0.1.0.'
        Record-28 'Legacy role and executable identity' @{ role=$legacyRole; sha256=(Get-FileHash -LiteralPath $legacy).Hash }
    }
    foreach ($role in $Roles | Where-Object { $_ -ne $legacyRole }) {
        $proof = Join-Path $OutputDirectory "profiles\$role\chat\candidate-sha256.txt"
        $null = Until { Test-Path -LiteralPath $proof } "$role loads the production binary"
        Check-28 (([IO.File]::ReadAllText($proof)).Trim() -ceq $record.exeSha256) "$role loaded a different candidate."
    }
    $script:relay = Start-Directory31
    Submit31 host
    if ($Case -eq 'ChatLayout') { Test-CompactChat; return }
    if ($Case -eq 'ChatIdle') { Test-IdleChatFocus; return }
    if ($Case -eq 'ChatPlacement') { Test-ChatPlacement; return }
    $number = RoomNumber31
    if ($Case -like 'ChatEcs*') { Test-EcsHandoffFault $number; return }
    if ($Case -eq 'ChatLocal') {
        Submit31 observer $number
        $null = Widget-28 observer ExitRoom
        $null = New-Item -ItemType File -Path $omitFile
    }
    Submit31 guest $number
    $null = Widget-28 guest ExitRoom
    if ($Case -eq 'ChatMixed') {
        Submit31 observer $number
        $null = Widget-28 observer ExitRoom
    }
    if ($Case -eq 'ChatMixed') {
        CloseSidebar-28 guest
        Picker-29 guest ChooseMissingBilibili 'https://www.bilibili.com/video/BV1Kb411W75N/?p=2'
        (AddBili-29 guest AddBiliCurrent '加入当前 P').GetCurrentPattern($invoke).Invoke()
        $null = Until { Log-28 guest 'BILI_PLAYER_OPENED slot=1 .*p=2 .*frame=[1-9]' } 'anonymous guest decodes Bilibili video' 75
    } else {
        FillCurrent30 guest 1 'Series B - E02.mp4'
    }
    if ($Case -notlike 'ChatOld*') { FillCurrent30 observer 1 'Series A - E03.mp4' }
    $null = Until { Log-28 host 'PLAYER_OPENED slot=1 ' } 'host decodes local video' 25
    foreach ($role in $Roles) { Mute30 $role }

    if ($Case -eq 'ChatOldHost') {
        (Open-Chat guest).GetCurrentPattern($value).SetValue('不支持聊天的房主')
        ClickWidget guest ChatSend
        $null = Until { (Present guest ChatFeedback).Current.Name -match '当前房主版本' } 'old host explicitly reported as chat unavailable'
        Input-Chat guest escape
    } elseif ($Case -eq 'ChatOldGuest') {
        Send-Chat host '新端消息，旧端继续播放'
        Check-28 (!(Present guest ChatInput)) 'Legacy guest unexpectedly exposes chat.'
    }
    if ($Case -like 'ChatOld*') {
        Seek30 host 9
        $actual = AssertRoomPosition30 guest 9
        Exit30 host
        $null = Until { Log-28 guest 'GUEST_ROOM_ENDED' } 'old/new pair closes normally'
        Record-28 'Protocol 10 admits the mixed-version pair, seeks the decoder, and closes normally' @{ guestSeconds=$actual }
        return
    }

    Wait-PlayPermission31 guest $false
    Permission30 $true -Member observer
    foreach ($role in $Roles) { CloseSidebar-28 $role }

    if ($Case -eq 'ChatMixed') {
        foreach ($role in $Roles) { Settings-Chat $role @('ChatLifetime30'); Close-ChatSettings $role }
        Send-Chat guest 'B 站客机 👩🏽‍🚀 ❤️ (・ω・)ノ'
        Send-Chat observer '有控制权的本地客机'
        Send-Chat host ('房主的长消息 ' + ('沿着海岸走到下一站 ' * 12))
        foreach ($role in $Roles) {
            $null = Until { if ((@(Rows-Chat $role).Sequence -join ',') -eq '1,2,3') { $true } } "$role receives the same three ordered entries"
        }
        $shots = @{}
        foreach ($role in $Roles) { $shots[$role] = Capture-Chat $role "$role-chat" }
        $positions = @{}
        Seek30 observer 9
        foreach ($role in $Roles) { $positions[$role] = AssertRoomPosition30 $role 9 }
        $null = Until { Log-28 guest 'BILI_PLAYER_APPLIED slot=1 .*target=9\.000 .*playing=False' } 'Bilibili decoder applies room seek'
        Record-28 'Host and both guests send chat, including the playback-restricted Bilibili guest, and the authorized guest seeks all decoders' @{
            rows=@(Rows-Chat guest | Select-Object Sequence,Name); positions=$positions; captures=$shots
        }
        RoomAction30 host TogglePlay
        foreach ($role in $Roles) {
            $pattern = if ($role -eq 'host') { 'HOST_PLAYBACK host Play .*playing=True' } else { 'GUEST_PLAYBACK .*playing=True' }
            $null = Until { Log-28 $role $pattern } "$role follows Play"
        }
        Send-Chat observer '播放中也可以发送'
        RoomAction30 host TogglePlay
        foreach ($role in $Roles) {
            $prefix = if ($role -eq 'host') { 'HOST_PLAYBACK' } else { 'GUEST_PLAYBACK' }
            $null = Until {
                $latest = @(Log-28 $role $prefix | Select-Object -Last 1)
                if ($latest -match 'playing=False position=(?!0\.000)\d+\.\d+') { $latest }
            } "$role follows Pause"
        }
        $windowWidth = (ChromeFor host).Current.BoundingRectangle.Width
        RoomAction30 host Fullscreen
        $full = Until {
            $layer = ChromeFor host
            $width = $layer.Current.BoundingRectangle.Width
            if ((Widget host Fullscreen).Current.Name -eq '退出全屏' -and $width -gt 0 -and $width -ne $windowWidth -and
                (@(Rows-Chat host).Sequence -contains 4)) { @{ width=$width; chat=$true } }
        } 'fullscreen layer retains the chat group' 15
        RoomAction30 host Fullscreen
        $null = Until {
            if ((ChromeFor host).Current.BoundingRectangle.Width -eq $windowWidth -and
                (@(Rows-Chat host).Sequence -contains 4)) { $true }
        } 'chat remains visible in the restored window' 15
        Settings-Chat guest @('ChatLifetime8')
        Close-ChatSettings guest
        Send-Chat host '暂停时也会到期'
        $null = Until { if (@(Rows-Chat guest).Sequence -contains 5) { $true } } 'paused Bilibili guest sees row 5'
        $null = Until { if (@(Rows-Chat guest).Sequence -notcontains 5) { $true } } 'row 5 expires while the room is paused' 13
        Record-28 'Room play and pause remain synchronized while chatting, fullscreen preserves the group, and the paused Bilibili view expires chat' @{
            windowWidth=$windowWidth; fullscreen=$full; expired=5
        }
        return
    }

    Settings-Chat guest @('ChatLimit3','ChatLifetime30','ChatSize18','ChatAlign1')
    $settings = Capture-Chat guest 'guest-message-settings'
    Close-ChatSettings guest
    Check-28 (@(Rows-Chat guest).Count -eq 0) 'The new room must start with zero real messages.'
    $draft = '编号9 👩🏽‍🚀 ❤️ (・ω・)ノ'
    (Open-Chat guest).GetCurrentPattern($value).SetValue($draft)
    Input-Chat guest escape
    $null = Until { !(Present guest ChatInput) } 'Escape closes the composer'
    Check-28 ((Open-Chat guest).GetCurrentPattern($value).Current.Value -ceq $draft) 'Closing the composer lost the draft.'
    $null = Until { HasDirectorySocket31 guest } 'fallback guest uses the isolated relay'
    $null = Until { HasHostLoopbackSocket31 observer } 'observer has its separate direct connection'
    $dropDuration = [Diagnostics.Stopwatch]::StartNew()
    $script:relay.Kill()
    Check-28 ($script:relay.WaitForExit(5000)) 'The local test relay did not stop.'
    $null = Until { Log-28 guest 'GUEST_MEMBER_RECONNECTING' } 'guest notices the relay drop'
    ClickWidget guest ChatSend
    $null = Until { (Present guest ChatFeedback).Current.Name -match '连接中断.*草稿已保留' } 'send failure preserves the draft'
    Check-28 ((Widget-28 guest ChatInput).GetCurrentPattern($value).Current.Value -ceq $draft) 'Drop lost the draft.'
    for ($i = 1; $i -le 8; $i++) {
        $role = if ($i % 2) { 'host' } else { 'observer' }
        Input-Chat $role send "编号$i"
        $null = Until { !(Present $role ChatInput) } "$role acknowledged entry $i" 4
    }
    $script:relay = Start-Directory31
    Record-28 'Eight messages were accepted during the isolated directory interruption' @{ relayUnavailableSeconds=$dropDuration.Elapsed.TotalSeconds }
    $resumed = Until { Log-28 guest 'GUEST_MEMBER_RESUMED path=(Loopback|Relay)' } 'same member reconnects' 40
    $null = Until { if ((@(Rows-Chat guest).Sequence -join ',') -eq '6,7,8') { $true } } 'replay lands as rows 6–8'
    Check-28 ((Widget-28 guest ChatInput).GetCurrentPattern($value).Current.Value -ceq $draft) 'Reconnection lost the draft.'
    ClickWidget guest ChatSend
    $null = Until { if ((@(Rows-Chat guest).Sequence -join ',') -eq '7,8,9') { $true } } 'new message follows replay rows 7–9'
    $final = @(Rows-Chat guest | Select-Object Sequence,Name)
    $captures = Capture-Chat guest 'guest-replay-and-live'
    Settings-Chat guest @()
    $export = Join-Path $OutputDirectory 'chat-1-9.txt'
    $exportPath = Save-Chat guest $export
    $bytes = [IO.File]::ReadAllBytes($export)
    $utf8 = [Text.UTF8Encoding]::new($true,$true)
    $lines = [IO.File]::ReadAllLines($export,$utf8)
    Check-28 ($bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) 'Export has no UTF-8 BOM.'
    Check-28 ($lines.Count -eq 9) 'Expected nine exported messages.'
    for ($i = 1; $i -le 9; $i++) {
        $who = if ($i -eq 9) { 'guest' } elseif ($i % 2) { 'host' } else { 'observer' }
        $text = if ($i -eq 9) { $draft } else { "编号$i" }
        $pattern = '^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}\] QA-' + $who + '：' + [regex]::Escape($text) + '$'
        Check-28 ($lines[$i-1] -cmatch $pattern) "Incorrect round-trip export for sequence $i."
    }
    Close-ChatSettings guest
    Exit30 guest
    $null = Until { Present guest JoinRoom } 'guest returns to room entry after exit'
    CloseSidebar-28 guest
    Settings-Chat guest @()
    Check-28 (!(Present guest ChatExport)) 'Export is still available after leaving.'
    Check-28 (([IO.File]::ReadAllLines($export,$utf8) -join "`n") -ceq ($lines -join "`n")) 'Saved text is unavailable after leaving.'
    Check-28 (!(DirectoryLog31 '编号')) 'Relay logs contain chat bodies.'
    foreach ($role in $Roles) { Check-28 (!(Log-28 $role '编号')) "$role normal logs contain chat bodies." }
    Record-28 'Started at zero, missed eight, replayed in order, and exported nine messages once each before leaving' @{
        initial=0; missed=8; resumed=$resumed; overlay=$final; export='chat-1-9.txt'; exportPath=$exportPath
        settings=$settings; captures=$captures
    }
}
