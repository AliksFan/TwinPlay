function Initialize-Preview28Scenario {
    if ($Case -eq 'VLC') {
        $clip = Join-Path $FixtureDirectory 'Series A - E01.mp4'
        Set-FixtureProfile28 host @((LocalSlot-28 $clip))
    }
}

function VideoPoint-28([double]$Horizontal = .49,[double]$Vertical = .47) {
    $r = Rectangle host
    @([int]($r.Left+($r.Right-$r.Left)*$Horizontal),[int]($r.Top+($r.Bottom-$r.Top)*$Vertical))
}

function Move-28([int]$X,[int]$Y,[switch]$Outside) {
    if (!$Outside) { Check-28 (OwnedPoint host $X $Y) "Playback point $X,$Y is outside the test process." }
    Check-28 ([TwinPlayAcceptanceWindow]::SetCursorPos($X,$Y)) 'Failed to position the native cursor.'
}

function Stage-Fullscreen28([bool]$Fullscreen) {
    $shape = if ($Fullscreen) {'退出全屏'} else {'全屏'}
    $null = Until { (Widget host Fullscreen).Current.Name -eq $shape } "expected fullscreen=$Fullscreen"
}

function Read-Cursor28 { [TwinPlayPreview28Cursor]::Read() }

function Show-Cursor28 {
    $p = VideoPoint-28
    $q = VideoPoint-28 .53
    Move-28 $p[0] $p[1]
    Start-Sleep -Milliseconds 55
    Move-28 $q[0] $q[1]
    $null = Until { (Read-Cursor28) -ne 'hidden' -and (Present host SeekVideo) } 'native cursor and controls wake by actual motion' 4
}

function Check-Idle28([string]$Mode) {
    Show-Cursor28
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $null = Until { (Read-Cursor28) -eq 'hidden' -and !(Present host SeekVideo) -and !(Present host ShowEpisodes) } "$Mode idle hides native cursor and both bars" 4.5
    $seconds = $watch.Elapsed.TotalSeconds
    Check-28 ($seconds -gt 2.2 -and $seconds -lt 3.7) "Unexpected $Mode idle time: $seconds seconds."
    $hidden = Shot-28 host "$Mode-idle-hidden"
    if ($Mode -eq 'window') {
        $r = Rectangle host
        $p = VideoPoint-28
        Move-28 ($r.Right+35) $p[1] -Outside
        $null = Until { [Windows.Forms.Application]::DoEvents(); (Read-Cursor28) -eq 'arrow' } 'system arrow restored outside the player' 4
    }
    Show-Cursor28
    Record-28 "$Mode idle hides cursor and bars; physical motion wakes both" @{
        idleSeconds=$seconds; outsideArrow=($Mode -eq 'window'); hidden=$hidden; awake=(Shot-28 host "$Mode-awake")
    }
}

function Click-Video28 {
    $p = VideoPoint-28 .54
    Move-28 $p[0] $p[1]
    [TwinPlayAcceptanceWindow]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    [TwinPlayAcceptanceWindow]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
}

function Check-PlaybackInput28([string]$Mode) {
    Show-Cursor28
    Click-Video28
    $null = Until { (Read-Cursor28) -eq 'hidden' -and !(Present host SeekVideo) } "$Mode blank click hides controls"
    Start-Sleep -Milliseconds 620
    Click-Video28
    $null = Until { (Read-Cursor28) -ne 'hidden' -and (Present host SeekVideo) } "$Mode same-point click wakes controls"
    NativeKey host 32
    $null = Until { (Widget host TogglePlay).Current.Name -eq '暂停' } "$Mode physical Space plays"
    NativeKey host 32
    $null = Until { (Widget host TogglePlay).Current.Name -eq '播放' } "$Mode physical Space pauses"
    Seek-28 12
    $before = Position host
    NativeKey host 39
    $after = Until {
        $position = Position host
        if ([Math]::Abs($position - $before - 5) -lt .95) { $position }
    } "$Mode physical Right moves about five seconds" 12
    Record-28 "$Mode playback surface clicks, Space and Right" @{ from=$before; to=$after }
}

function Playback-28([bool]$Playing) {
    $name = if ($Playing) { '暂停' } else { '播放' }
    if ((Widget-28 host TogglePlay).Current.Name -ne $name) {
        Show-Cursor28
        Click-28 host (Widget-28 host TogglePlay)
    }
    $null = Until { (Widget host TogglePlay).Current.Name -eq $name } "playing=$Playing"
}

function Seek-28([double]$Seconds) {
    (Widget-28 host SeekVideo).GetCurrentPattern($range).SetValue($Seconds)
    Start-Sleep -Milliseconds 800
}

function Sample-Audio28([string]$Stage) {
    $app = ProcessFor host
    $audioPid = $app.Id
    if ($Case -eq 'Bilibili') {
        if (!$script:biliAudioPid28) {
            $probe = Join-Path $BaselineRoot 'evidence/preview19-player-controls/AudioPeak.ps1'
            $renderer = & $probe -ProcessId $app.Id -Samples 5 -IntervalMs 200 |
                Sort-Object Peak -Descending | Select-Object -First 1
            if ($renderer -and $renderer.Peak -gt .001) { $script:biliAudioPid28 = [int]$renderer.ProcessId }
        }
        if ($script:biliAudioPid28) { $audioPid = $script:biliAudioPid28 }
        # Use the same passage in each ratio sample regardless of current UI playback time.
        Seek-28 103
    }
    $tone = if ($Case -eq 'VLC') { 440 } else { 0 }
    $raw = & $meterPath $audioPid 1200 $tone
    $measurement = $raw | ConvertFrom-Json
    Check-28 ($LASTEXITCODE -eq 0 -and $measurement.pid -eq $audioPid -and $measurement.frames -gt 10000) "Invalid WASAPI capture at $Stage."
    if (!$result.audio) { $result.audio = [ordered]@{} }
    $result.audio[$Stage] = $measurement
    $measurement
}

function Check-Volume28([string]$Mode) {
    Playback-28 $true
    Show-Cursor28
    Click-28 host (Widget-28 host AudioOptions)
    $slider = Widget-28 host AudioVolume
    $access = $slider.GetCurrentPattern($range)
    $access.SetValue(100)
    $bounds = $slider.Current.BoundingRectangle
    $x = [int]($bounds.Left+$bounds.Width/2)
    $clickY = [int]($bounds.Top+$bounds.Height*.74)
    $upper = Sample-Audio28 "$Mode full output"
    Move-28 $x $clickY
    Start-Sleep -Milliseconds 90
    [TwinPlayAcceptanceWindow]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    [TwinPlayAcceptanceWindow]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
    $low = Until {
        $n = [int]$access.Current.Value
        if ($n -ge 15 -and $n -le 40 -and (Widget host AudioVolumeLabel).Current.Name -eq "$n") { $n }
    } "$Mode physical track click and numeric volume"
    $volumeShot = Shot-28 host "$Mode-volume-track"
    $lower = Sample-Audio28 "$Mode physically lowered output"
    $dragStart = [int]($bounds.Top+$bounds.Height*.58)
    $dragEnd = [int]($bounds.Top+$bounds.Height*.23)
    Move-28 $x $dragStart
    Start-Sleep -Milliseconds 70
    [TwinPlayAcceptanceWindow]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    try {
        foreach ($i in 1..8) {
            Move-28 $x ([int]($dragStart+($dragEnd-$dragStart)*$i/8))
            Start-Sleep -Milliseconds 30
        }
    } finally { [TwinPlayAcceptanceWindow]::mouse_event(4,0,0,0,[UIntPtr]::Zero) }
    $high = Until {
        $n = [int]$access.Current.Value
        if ($n -ge 65 -and $n -le 95 -and (Widget host AudioVolumeLabel).Current.Name -eq "$n") { $n }
    } "$Mode physically dragged track and numeric volume"
    $increased = Sample-Audio28 "$Mode physically raised output"
    $muteControl = if ($ExpectedVersion -eq '0.1.0-preview.29') { 'AudioOptions' } else { 'MuteAudio' }
    Click-28 host (Widget-28 host $muteControl)
    $null = Widget-28 host AudioVolume
    $muted = Sample-Audio28 "$Mode muted"
    Click-28 host (Widget-28 host $muteControl)
    $null = Widget-28 host AudioVolume
    $unmuted = Sample-Audio28 "$Mode restored"
    $levels = "$($upper.rms) / $($lower.rms) / $($increased.rms) / $($muted.rms) / $($unmuted.rms)"
    Check-28 ($upper.rms -gt .001 -and $lower.rms -gt .00025 -and $lower.rms -lt .86*$upper.rms -and
        $increased.rms -gt 1.3*$lower.rms -and $muted.rms -lt .00065 -and $unmuted.rms -gt .0007) "$Mode WASAPI gain/mute did not follow physical input ($levels)."
    Check-28 ([int]$access.Current.Value -eq $high) 'Mute changed the stored per-player slider value.'
    Record-28 "$Mode physical track click, drag and mute verified with WASAPI process capture" @{
        values=@(100,$low,$high); full=$upper; lowered=$lower; raised=$increased; muted=$muted; restored=$unmuted; screenshot=$volumeShot
    }
    NativeKey host 27
    $null = Until { !(Present host AudioVolume) } "$Mode Escape dismisses volume"
    Playback-28 $false
}

function Test-Preview28Scenario {
    Add-Type -AssemblyName System.Windows.Forms,System.Drawing
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class TwinPlayPreview28Cursor {
    [StructLayout(LayoutKind.Sequential)]
    struct CursorInfo { public int Size, Flags; public IntPtr Handle; public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] static extern IntPtr LoadCursor(IntPtr instance, IntPtr id);
    public static string Read() {
        var info = new CursorInfo { Size = Marshal.SizeOf(typeof(CursorInfo)) };
        if (!GetCursorInfo(ref info)) throw new InvalidOperationException("GetCursorInfo failed");
        if ((info.Flags & 1) == 0 || info.Handle == IntPtr.Zero) return "hidden";
        return info.Handle == LoadCursor(IntPtr.Zero, new IntPtr(32512)) ? "arrow" : "visible";
    }
}
'@
    $script:biliAudioPid28 = 0
    $meterPath = $env:TWINPLAY_PREVIEW28_WASAPI
    if (!$meterPath) {
        $meterPath = Join-Path $PSScriptRoot '../preview25/MeasureAudio.exe'
    }
    $meterPath = (Get-Item -LiteralPath $meterPath).FullName
    $backdrop = [Windows.Forms.Form]::new()
    try {
        $backdrop.AutoScaleMode = [Windows.Forms.AutoScaleMode]::None
        $backdrop.FormBorderStyle = [Windows.Forms.FormBorderStyle]::None
        $backdrop.ShowInTaskbar = $false
        $backdrop.StartPosition = [Windows.Forms.FormStartPosition]::Manual
        $backdrop.Bounds = [Windows.Forms.Screen]::PrimaryScreen.Bounds
        $backdrop.BackColor = [Drawing.Color]::FromArgb(78,98,110)
        $backdrop.Show()
        $backdrop.Update()
        $null = Until { WindowFor host } 'assigned player window'
        Activate host
        $handle = [IntPtr](WindowFor host).Current.NativeWindowHandle
        Check-28 ([TwinPlayAcceptanceWindow]::MoveWindow($handle,95,85,930,650,$true)) 'Could not size the test window.'
        if ($Case -eq 'Bilibili') {
            Click-28 host (Widget-28 host ChooseMissingBilibili)
            $entry = Until { OwnedElement-28 host VideoUrl } 'anonymous Bilibili picker'
            $entry.GetCurrentPattern($value).SetValue('https://www.bilibili.com/video/BV1Kb411W75N/?p=2')
            (Until { OwnedElement-28 host LoadBilibili } 'open P2 in official WebView').GetCurrentPattern($invoke).Invoke()
            $null = Until { Log-28 host 'BILI_PREVIEW_OPENED BV1Kb411W75N p=2 ' } 'anonymous P2 preview decoded' 55
            $add = Until {
                $item = OwnedElement-28 host AddBiliCurrent
                if ($item -and $item.Current.IsEnabled) { $item }
            } 'choose exact P2'
            $add.GetCurrentPattern($invoke).Invoke()
            $opened = Until { Log-28 host 'BILI_PLAYER_OPENED slot=1 .*bv=BV1Kb411W75N p=2 ' } 'anonymous P2 player decoded' 50
        } elseif ($Case -eq 'VLC') {
            $opened = Until { Log-28 host 'PLAYER_OPENED slot=1 ' } 'fixture decoded through packaged VLC' 20
        } else { throw "Unknown controls scenario $Case." }
        Controls-28 host
        Playback-28 $false
        Record-28 'Playback reached actual decoder ready state' $opened
        Check-Idle28 window
        Check-PlaybackInput28 window
        Check-Volume28 window

        Show-Cursor28
        Click-28 host (Widget-28 host Fullscreen)
        Stage-Fullscreen28 $true
        Check-Idle28 fullscreen
        Check-PlaybackInput28 fullscreen
        Check-Volume28 fullscreen
        Show-Cursor28
        NativeKey host 27
        Stage-Fullscreen28 $false
        Record-28 'Fullscreen exits through physical Escape with actual controls present' @{ screenshot=(Shot-28 host 'return-to-window') }
    } finally { $backdrop.Dispose() }
}
