param(
    [Parameter(Mandatory)][string]$SessionFile,
    [ValidateSet('Chrome','Bilibili','Room','All')][string]$Stage = 'All',
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..'),
    [string]$AudioMeter
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../preview24/AcceptanceUi.ps1') $SessionFile $BaselineRoot
. (Join-Path $PSScriptRoot 'Capture-Preview25.ps1')
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Preview25Window {
    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hwnd);
}
'@
$fixtures = Join-Path $BaselineRoot 'evidence/preview19-player-controls/fixtures'
$clip1 = (Resolve-Path (Join-Path $fixtures 'Episode01.mp4')).Path
$clip2 = (Resolve-Path (Join-Path $fixtures 'Episode02.mp4')).Path
if (!$AudioMeter) { $AudioMeter=Join-Path $PSScriptRoot '../../evidence/preview25-audio-meter/MeasureAudio.exe' }
$AudioMeter = (Resolve-Path -LiteralPath $AudioMeter).Path
$windowPattern = [Windows.Automation.WindowPattern]::Pattern
$webAudioProbe=Join-Path $BaselineRoot 'evidence/preview19-player-controls/AudioPeak.ps1'
$rendererAudioProcess=@{}
function Check([bool]$Valid,[string]$Reason) { if (!$Valid) { throw $Reason } }
function NameOf([string]$Role,[string]$Id) { (Widget $Role $Id).Current.Name }
function HasName([string]$Role,[string]$Id,[string]$Name) {
    $null = Until { (NameOf $Role $Id) -eq $Name } "$Role $Id $Name"
}
function Wake([string]$Role) {
    Activate $Role
    MovePointer $Role
}
function ArrangeSingle([string]$Role) {
    foreach ($other in $session.processes.PSObject.Properties.Name) {
        if ($other -eq $Role -or !(Get-Process -Id $session.processes.$other.id -ErrorAction SilentlyContinue)) { continue }
        (WindowFor $other).GetCurrentPattern($windowPattern).SetWindowVisualState([Windows.Automation.WindowVisualState]::Minimized)
    }
    Wake $Role
    $area=[Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $handle=[IntPtr](WindowFor $Role).Current.NativeWindowHandle
    if (![TwinPlayAcceptanceWindow]::MoveWindow($handle,$area.Left+85,$area.Top+65,
        [Math]::Min($area.Width-150,1160),[Math]::Min($area.Height-130,760),$true)) { throw "Could not arrange $Role window" }
    Start-Sleep -Milliseconds 280
    Wake $Role
}
function ClickOrKey([string]$Role,[string]$Id) {
    Activate $Role
    $target=Until { Present $Role $Id } "$Role $Id"
    $b=$target.Current.BoundingRectangle
    if ((WindowPid (Hit ([int]($b.Left+$b.Width/2)) ([int]($b.Top+$b.Height/2)))) -eq $session.processes.$Role.id) {
        PhysicalButton $Role $Id
        return
    }
    Record 'keyboard used for an occluded control' @{role=$Role;control=$Id}
    $target.SetFocus()
    $null=Until { $uia::FocusedElement.Current.AutomationId -eq $Id -and $uia::FocusedElement.Current.ProcessId -eq $session.processes.$Role.id } "$Role focus on $Id"
    NativeKey $Role 32
}
function NativeDrag([string]$Role,[int]$X,[int]$Y,[int]$Dx,[int]$Dy) {
    CheckHit $Role $X $Y
    [void][TwinPlayAcceptanceWindow]::SetCursorPos($X,$Y)
    [TwinPlayAcceptanceWindow]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    try {
        foreach ($step in 1..8) {
            [void][TwinPlayAcceptanceWindow]::SetCursorPos(($X+$Dx*$step/8),($Y+$Dy*$step/8))
            Start-Sleep -Milliseconds 60
        }
    } finally { [TwinPlayAcceptanceWindow]::mouse_event(4,0,0,0,[UIntPtr]::Zero) }
    Start-Sleep -Milliseconds 350
}
function Metrics([string]$Role) {
    $outer = Rectangle $Role
    $layer = (ChromeFor $Role).Current.BoundingRectangle
    $screen = [Windows.Forms.Screen]::FromPoint([Drawing.Point]::new(
        [int](($outer.Left+$outer.Right)/2),[int](($outer.Top+$outer.Bottom)/2)))
    [pscustomobject]@{dpi=[Preview25Window]::GetDpiForWindow([IntPtr](WindowFor $Role).Current.NativeWindowHandle);
        outer=$outer;layer=$layer;screen=$screen.Bounds;work=$screen.WorkingArea}
}
function CloseToRect($Actual,$Expected) {
    [Math]::Abs($Actual.Left-$Expected.Left) -le 2 -and [Math]::Abs($Actual.Top-$Expected.Top) -le 2 -and
        [Math]::Abs($Actual.Right-$Expected.Right) -le 2 -and [Math]::Abs($Actual.Bottom-$Expected.Bottom) -le 2
}
function WindowModes([string]$Role,[switch]$FromMax) {
    Wake $Role
    $initial=Metrics $Role
    PhysicalButton $Role MaximizeWindow
    HasName $Role MaximizeWindow '还原窗口'
    $max=Until { $m=Metrics $Role; if (CloseToRect $m.layer $m.work) { $m } } "$Role maximum fits work area"
    Desktop $Role window-maximized
    if ($FromMax) {
        ClickOrKey $Role Fullscreen
        HasName $Role Fullscreen '退出全屏'
        $full=Until { $m=Metrics $Role; if (CloseToRect $m.layer $m.screen) { $m } } "$Role fullscreen fits monitor"
        Check (!(Present $Role MaximizeWindow)) 'fullscreen showed OS maximize'
        Desktop $Role player-fullscreen
        Surface $Role
        NativeKey $Role 27
        HasName $Role Fullscreen '全屏'
        HasName $Role MaximizeWindow '还原窗口'
        $null=Until { $m=Metrics $Role; CloseToRect $m.layer $m.work } "$Role fullscreen exited to window maximum"
    }
    PhysicalButton $Role MaximizeWindow
    HasName $Role MaximizeWindow '最大化窗口'
    $restored=Until { $m=Metrics $Role; if (CloseToRect $m.outer $initial.outer) { $m } } "$Role restored rectangle"
    Record 'native maximize and restore' @{role=$Role;initial=$initial;max=$max;fullscreen=$full;restored=$restored}
}
function Log([string]$Role,[string]$Pattern) {
    $file=Get-ChildItem -LiteralPath $session.logDirectory -Filter "*-$($session.processes.$Role.id).log" | Select-Object -First 1
    if ($file) { Select-String -LiteralPath $file.FullName -Pattern $Pattern | ForEach-Object Line }
}
function DialogWith([string]$Role,[string]$Id) {
    $windows=@(SameProcessWindows $Role) + @((WindowFor $Role).FindAll($desc,
        [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::Window)))
    foreach ($item in $windows) {
        if ($item -and $item.Current.Name -notin 'TwinPlay','TwinPlay 播放控件' -and (Control $item $Id)) { return $item }
    }
}
function InvokeDialog($Dialog,[string]$Id) { (Control $Dialog $Id).GetCurrentPattern($invoke).Invoke() }
function ClickDialog([string]$Role,$Dialog,[string]$Id) {
    $control=Control $Dialog $Id
    $b=$control.Current.BoundingRectangle
    $x=[int]($b.Left+$b.Width/2)
    $y=[int]($b.Top+$b.Height/2)
    if ((WindowPid (Hit $x $y)) -eq $session.processes.$Role.id) { ClickPoint $Role $x $y }
    else {
        Record 'automation used for an occluded comparison control' @{role=$Role;control=$Id}
        InvokeDialog $Dialog $Id
    }
}
function SetPlay([string]$Role,[bool]$Playing) {
    Wake $Role
    $expected=if ($Playing) {'暂停'} else {'播放'}
    if ((NameOf $Role TogglePlay) -ne $expected) { ClickOrKey $Role TogglePlay }
    HasName $Role TogglePlay $expected
}
function HoverAudio([string]$Role) {
    Wake $Role
    $b=(Until { Present $Role AudioOptions } "$Role speaker").Current.BoundingRectangle
    $x=[int]($b.Left+$b.Width/2)
    $y=[int]($b.Top+$b.Height/2)
    if ((WindowPid (Hit $x $y)) -eq $session.processes.$Role.id) {
        [void][TwinPlayAcceptanceWindow]::SetCursorPos($x,$y)
    } else { ClickOrKey $Role AudioOptions }
    Until { Present $Role AudioVolume } "$Role vertical audio flyout"
}
function Peak([string]$Role,[string]$Phase) {
    $processId=$session.processes.$Role.id
    if ($rendererAudioProcess.ContainsKey($Role)) {
        $processId=$rendererAudioProcess[$Role]
        (Widget $Role SeekVideo).GetCurrentPattern($range).SetValue(103)
        Start-Sleep -Milliseconds 460
    }
    $measurement=& $AudioMeter $processId 1400 0 | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $measurement.pid -ne $processId -or $measurement.frames -lt 10000) {
        throw "Failed to measure app audio for $Role $Phase"
    }
    Record 'WASAPI process loopback' @{role=$Role;phase=$Phase;measurement=$measurement}
    [double]$measurement.peak
}
function CheckAudio([string]$Role) {
    Wake $Role
    $start=if ($Role -eq 'existing') {103} else {15}
    if ((Widget $Role SeekVideo).GetCurrentPattern($range).Current.Maximum -gt $start+10) { Drag $Role $start }
    SetPlay $Role $true
    if ($Role -eq 'existing') {
        $renderer=& $webAudioProbe -ProcessId $session.processes.$Role.id -Samples 5 -IntervalMs 200 |
            Sort-Object Peak -Descending | Select-Object -First 1
        if (!$renderer -or $renderer.Peak -le .001) { throw 'No active Bilibili WebView audio render session' }
        $rendererAudioProcess[$Role]=$renderer.ProcessId
    }
    $slider=HoverAudio $Role
    $b=$slider.Current.BoundingRectangle
    Check ($b.Top -lt (Present $Role AudioOptions).Current.BoundingRectangle.Top -and $b.Height -gt $b.Width*2) 'volume is not vertical above speaker'
    Desktop $Role volume
    $full=Peak $Role 'vol100'
    ClickPoint $Role ([int]($b.Left+$b.Width/2)) ([int]($b.Top+$b.Height*.72))
    $gain=[int]$slider.GetCurrentPattern($range).Current.Value
    Check ($gain -ge 10 -and $gain -le 45 -and (NameOf $Role AudioVolumeLabel) -eq "$gain") "physical volume and value differed: $gain"
    $lower=Peak $Role 'slider-lower'
    PhysicalButton $Role MuteAudio
    HasName $Role MuteAudio '恢复音量'
    $muted=Peak $Role 'mute'
    PhysicalButton $Role MuteAudio
    HasName $Role MuteAudio '静音'
    $restored=Peak $Role 'restore'
    Check ($full -gt .001 -and $lower -gt .0005 -and $lower -lt $full*.8 -and $muted -lt .0005 -and $restored -gt .0005) "$Role audio endpoint mute and restore failed"
    Check ([int]$slider.GetCurrentPattern($range).Current.Value -eq $gain) 'mute changed gain'
    Surface $Role
    for ($i=0; $i -lt 22 -and $uia::FocusedElement.Current.AutomationId -ne 'AudioOptions'; $i++) {
        NativeKey $Role 9
        Start-Sleep -Milliseconds 85
    }
    Check ($uia::FocusedElement.Current.AutomationId -eq 'AudioOptions') 'Tab did not reach speaker'
    $null=Until { Present $Role AudioVolume } 'keyboard opened volume'
    NativeKey $Role 9
    $null=Until { $uia::FocusedElement.Current.AutomationId -eq 'AudioVolume' } 'Tab reached slider'
    NativeKey $Role 38
    $keyGain=[int](Widget $Role AudioVolume).GetCurrentPattern($range).Current.Value
    Check ($keyGain -gt $gain) 'Arrow Up did not increase volume'
    NativeKey $Role 27
    $null=Until { !(Present $Role AudioVolume) } 'Escape dismissed volume'
    Record 'physical audio, keyboard, mute and restore' @{role=$Role;gain=$gain;keyGain=$keyGain;peak100=$full;peakReduced=$lower;peakMuted=$muted;peakRestored=$restored}
    SetPlay $Role $false
}
function OpenRoomPanel([string]$Role,[bool]$HostRole) {
    if ((NameOf $Role ShowMembers) -like '房间成员，*') {
        if (Present $Role CloseSidebar) { ClickOrKey $Role CloseSidebar }
        return
    }
    ClickOrKey $Role ShowMembers
    $mode=if ($HostRole) {'HostMode'} else {'JoinMode'}
    (Present $Role $mode).GetCurrentPattern($selection).Select()
    (Present $Role Nickname).GetCurrentPattern($value).SetValue("preview25-window-$Role")
    if (!$HostRole) { (Present $Role HostAddress).GetCurrentPattern($value).SetValue($session.address) }
    ClickOrKey $Role Submit
    $null=Until { Present $Role ExitRoom } "$Role connected" 25
    ClickOrKey $Role CloseSidebar
}
function BatchLocal([string]$Role) {
    Wake $Role
    ClickOrKey $Role ShowEpisodes
    ClickOrKey $Role ImportFiles
    FileDialog $Role '批量选入视频（替换本机分集表）' ('"{0}" "{1}"' -f $clip1,$clip2)
    Wake $Role
    ClickOrKey $Role CloseSidebar
}
function EndOfClip([string]$Role) {
    $duration=(Widget $Role SeekVideo).GetCurrentPattern($range).Current.Maximum
    SeekAt $Role ($duration - 2.7)
    SetPlay $Role $true
}
function SeekAt([string]$Role,[double]$Seconds) {
    Wake $Role
    $seek=Until { Present $Role SeekVideo } "$Role seek bar"
    $b=$seek.Current.BoundingRectangle
    if ((WindowPid (Hit ([int]($b.Left+$b.Width/2)) ([int]($b.Top+$b.Height/2)))) -eq $session.processes.$Role.id) {
        Drag $Role $Seconds
    } else {
        Record 'automation used for occluded seek' @{role=$Role;seconds=$Seconds}
        $seek.GetCurrentPattern($range).SetValue($Seconds)
    }
}
try {
    if ($Stage -in 'Chrome','All') {
        $role='host'
        ArrangeSingle $role
        $initial=Metrics $role
        Check ($initial.layer.Top-$initial.outer.Top -le 10*$initial.dpi/96) 'normal view has title-bar-sized inset'
        Desktop $role normal-startup
        PhysicalButton $role ShowMore
        PhysicalButton $role AlignFrames
        HasName $role RoomFeedbackText '加入房间后，客机可以与房主画面对照。'
        PhysicalButton $role CloseMore
        WindowModes $role
        PhysicalButton $role MinimizeWindow
        $null=Until { (WindowFor $role).GetCurrentPattern($windowPattern).Current.WindowVisualState -eq
            [Windows.Automation.WindowVisualState]::Minimized } 'IsMinimized'
        Activate $role
        Check (CloseToRect (Metrics $role).outer $initial.outer) 'minimize changed restore location'
        $r=Rectangle $role
        NativeDrag $role ($r.Left+210) ($r.Top+36) 68 35
        $moved=Rectangle $role
        Check ($moved.Left-$r.Left -gt 25 -and $moved.Top-$r.Top -gt 13 -and
            $moved.Right-$moved.Left -eq $r.Right-$r.Left) 'drag did not translate native HWND'
        PhysicalButton $role ChooseMissingVideo
        FileDialog $role '为第 1 集选择本地视频' $clip1
        $null=Until { Log $role 'PLAYER_OPENED slot=1' } 'VLC decoded' 25
        Wake $role
        $r=Rectangle $role
        NativeDrag $role ($r.Right-3) ([int](($r.Top+$r.Bottom)/2)) -75 0
        $edge=Rectangle $role
        Check ($edge.Right -lt $r.Right-50 -and $edge.Bottom -eq $r.Bottom) 'right edge did not resize with VLC'
        NativeDrag $role ($edge.Right-3) ($edge.Bottom-3) -655 -430
        $narrow=Metrics $role
        $width=($narrow.outer.Right-$narrow.outer.Left)*96/$narrow.dpi
        Check ($width -ge 479 -and $width -le 500) "narrow window did not hit minimum width: $width"
        PhysicalButton $role ShowMore
        Check ([bool](Present $role AlignFrames)) 'comparison unreachable at narrow width'
        Check ([bool](Present $role AudioOptions)) 'speaker unreachable at narrow width'
        Desktop $role narrow-gear
        PhysicalButton $role CloseMore
        Record 'minimize, move and resize at system DPI' @{initial=$initial;moved=$moved;edge=$edge;narrow=$narrow;width=$width}
        Surface $role 2
        HasName $role Fullscreen '退出全屏'
        Surface $role
        NativeKey $role 27
        HasName $role Fullscreen '全屏'
        WindowModes $role -FromMax
        PhysicalButton $role ShowEpisodes
        Desktop $role vlc-episodes
        PhysicalButton $role CloseSidebar
        CheckAudio $role
        Surface $role
        $beforeIntro=Position $role
        NativeKey $role 79
        $null=Until { [Math]::Abs((Position $role)-$beforeIntro-90) -lt .7 } 'physical O skipped default intro'
        Record 'physical O retained' @{before=$beforeIntro;after=(Position $role)}
        BatchLocal $role
        HasName $role AutoAdvance '自动连播 · 关'
        PhysicalButton $role AutoAdvance
        HasName $role AutoAdvance '自动连播 · 开'
        EndOfClip $role
        $null=Until { Log $role 'PLAYER_OPENED slot=2 episodeRun=1' } 'solo auto-advance decoded second episode' 22
        SetPlay $role $false
        Record 'solo auto-advance opened second VLC media' @(Log $role 'PLAYER_OPENED slot=2 episodeRun=1')
    }
    if ($Stage -in 'Bilibili','All') {
        $role='existing'
        ArrangeSingle $role
        if (!(Log $role 'BILI_PLAYER_OPENED slot=1 .*bv=BV1Kb411W75N p=2 ')) {
            PhysicalButton $role ChooseMissingBilibili
            $picker=Until { DialogWith $role VideoUrl } 'public Bilibili picker'
            (Control $picker VideoUrl).GetCurrentPattern($value).SetValue('https://www.bilibili.com/video/BV1Kb411W75N/?p=2')
            InvokeDialog $picker LoadBilibili
            $null=Until { (Control $picker BiliFeedback).Current.Name -like '*P2 已就绪' } 'public BV P2 ready' 48
            InvokeDialog $picker UseBiliPart
            $null=Until { Log $role 'BILI_PLAYER_OPENED slot=1 .*bv=BV1Kb411W75N p=2 ' } 'public BV decoded on player surface' 48
            Wake $role
        } else { SetPlay $role $false }
        Wake $role
        Desktop $role bili-normal
        WindowModes $role -FromMax
        PhysicalButton $role ShowEpisodes
        Desktop $role bili-episodes
        PhysicalButton $role CloseSidebar
        CheckAudio $role
        SetPlay $role $true
        Wake $role
        Start-Sleep -Milliseconds 2300
        Check (!(Present $role ShowEpisodes) -and !(Present $role SeekVideo)) 'playing Bilibili controls did not hide'
        Surface $role
        $null=Until { Present $role ShowEpisodes } 'Bilibili controls woke from real input'
        PhysicalButton $role ShowMore
        PhysicalButton $role RoomLogin
        $login=Until { DialogWith $role ReturnFromBilibiliLogin } 'anonymous official Bilibili login'
        InvokeDialog $login ReturnFromBilibiliLogin
        $null=Until { !(DialogWith $role ReturnFromBilibiliLogin) } 'returned from official login'
        Wake $role
        if (Present $role CloseMore) { PhysicalButton $role CloseMore }
        SetPlay $role $false
        PhysicalButton $role CloseWindow
        $null=Until { !(Get-Process -Id $session.processes.$role.id -ErrorAction SilentlyContinue) } 'Bilibili closed from custom button'
        Record 'Bilibili controls auto-hide, wake, official login entry and native close' @{}
    }
    if ($Stage -in 'Room','All') {
        PlaceTestPair
        Wake host
        $null=Until { Log host 'PLAYER_OPENED slot=2' } 'solo established before room'
        OpenRoomPanel host $true
        OpenRoomPanel guest $false
        HasName guest ShowMembers '房间成员，2 人'
        BatchLocal guest
        Wake host
        ClickOrKey host ShowEpisodes
        $one=(Present host EpisodeList).FindAll($desc,[Windows.Automation.PropertyCondition]::new(
            $uia::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)) |
            Where-Object { $_.Current.Name -like '第 1 格，*' } | Select-Object -First 1
        $b=$one.Current.BoundingRectangle
        $x=[int]($b.Left+$b.Width/2)
        $y=[int]($b.Top+$b.Height/2)
        if ((WindowPid (Hit $x $y)) -eq $session.processes.host.id) {
            ClickPoint host $x $y
            [TwinPlayAcceptanceWindow]::mouse_event(8,0,0,0,[UIntPtr]::Zero)
            [TwinPlayAcceptanceWindow]::mouse_event(16,0,0,0,[UIntPtr]::Zero)
        } else {
            $one.GetCurrentPattern($selection).Select()
            $one.SetFocus()
            Record 'keyboard used to open an occluded episode menu' @{role='host';slot=1}
            NativeKey host 93
        }
        $item=Until { NamedMenuItem host '全房切集' } 'episode-context switch'
        $item.GetCurrentPattern($invoke).Invoke()
        $null=Until { Log guest 'PLAYER_OPENED slot=1' } 'guest followed room switch' 30
        ClickOrKey host CloseSidebar
        Wake host
        SeekAt host 45
        $null=Until { [Math]::Abs((Position guest)-(Position host)) -lt .5 -and (Position host) -gt 40 } 'paused synchronized position'
        ClickOrKey host ShowMore
        ClickOrKey host AlignFrames
        HasName host RoomFeedbackText '房主提供参考画面，客机可在自己的窗口发起对照。'
        ClickOrKey host CloseMore
        Wake guest
        Check (!(Present guest SeekVideo).Current.IsEnabled) 'guest had playback rights'
        Check (!(Present guest AutoAdvance).Current.IsEnabled) 'guest had auto-advance rights'
        ClickOrKey guest ShowMore
        Desktop guest comparison-entry
        ClickOrKey guest AlignFrames
        $comparison=Until { DialogWith guest ApplyAlignment } 'guest comparison from gear'
        $null=Until { Log guest 'GUEST_ALIGNMENT_BATCH .* frames=11 status=Complete' } 'eleven real host reference frames' 35
        $null=Until { (Control $comparison ApplyAlignment).Current.IsEnabled } 'guest local comparison image ready' 20
        CaptureDialog guest ([IntPtr]$comparison.Current.NativeWindowHandle) comparison-11-frames
        ClickDialog guest $comparison CancelAlignment
        $null=Until { !(DialogWith guest ApplyAlignment) } 'cancelled alignment'
        Check (!(Log guest 'GUEST_ALIGNMENT_APPLIED')) 'cancel applied an offset'
        Activate guest
        ClickOrKey guest AlignFrames
        $comparison=Until { DialogWith guest ApplyAlignment } 'second guest comparison'
        $null=Until { @(Log guest 'GUEST_ALIGNMENT_BATCH .* frames=11 status=Complete').Count -ge 2 } 'eleven real frames again' 35
        ClickDialog guest $comparison PreviewLater
        $null=Until { (Control $comparison ApplyAlignment).Current.IsEnabled } 'adjusted local comparison ready' 20
        ClickDialog guest $comparison ApplyAlignment
        $null=Until { Log guest 'GUEST_ALIGNMENT_APPLIED' } 'comparison applied recorded offset' 18
        Record 'non-controller guest compared, cancelled, then applied offset' @{
            host=@(Log host 'HOST_ALIGNMENT_BATCH');guest=@(Log guest 'GUEST_ALIGNMENT_BATCH|GUEST_ALIGNMENT_APPLIED')
        }
        ClickOrKey guest CloseMore
        SetPlay host $true
        Wake guest
        $null=HoverAudio guest
        ClickOrKey guest MuteAudio
        HasName guest MuteAudio '恢复音量'
        Check ((Peak guest 'room-only-guest-muted') -lt .0005) 'guest was not silent'
        Check ((Peak host 'room-host-while-guest-muted') -gt .001) 'guest mute affected host audio'
        ClickOrKey guest MuteAudio
        HasName guest MuteAudio '静音'
        Check ((Peak guest 'room-guest-restored') -gt .001) 'guest audio did not restore'
        SetPlay host $false
        Wake host
        HasName host AutoAdvance '自动连播 · 开'
        $before=@(Log guest 'PLAYER_OPENED slot=2').Count
        EndOfClip host
        $null=Until { @(Log guest 'PLAYER_OPENED slot=2').Count -gt $before } 'room end advanced guest VLC' 25
        SetPlay host $false
        Record 'room end advanced both VLC players' @{host=@(Log host 'PLAYER_OPENED slot=2');guest=@(Log guest 'PLAYER_OPENED slot=2')}
        Wake host
        if ((WindowPid (Hit 250 250)) -eq $session.processes.host.id) { Surface host } else { (Present host ShowMembers).SetFocus() }
        [TwinPlayAcceptanceWindow]::keybd_event(18,0,0,[UIntPtr]::Zero)
        try { NativeKey host 115 } finally { [TwinPlayAcceptanceWindow]::keybd_event(18,0,2,[UIntPtr]::Zero) }
        $null = Until { !(Get-Process -Id $session.processes.host.id -ErrorAction SilentlyContinue) } 'Alt+F4 closed active host and room'
        $null = Until { (NameOf guest ShowMembers) -eq '房间' } 'guest returned to solo'
        Wake guest
        ClickOrKey guest CloseWindow
        $null = Until { !(Get-Process -Id $session.processes.guest.id -ErrorAction SilentlyContinue) } 'custom close closed guest owner'
        Check (!(Get-NetTCPConnection -LocalPort $session.port -State Listen -ErrorAction SilentlyContinue)) 'test listener remained'
        Record 'native close cleaned room and Alt+F4 closed owner' @{port=$session.port}
    }
} catch {
    Record 'FAIL' @{stage=$Stage;message=$_.Exception.Message;where=$_.ScriptStackTrace}
    throw
}
