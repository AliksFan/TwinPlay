param([Parameter(Mandatory)][string]$SessionFile)

. (Join-Path $PSScriptRoot 'PlayerUi.ps1') $SessionFile
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class CinemaFileInput {
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput {
        public ushort Key, Character;
        public uint Flags, Time;
        public UIntPtr Extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr Extra;
    }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputData {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Input {
        public uint Type;
        public InputData Data;
    }
    [DllImport("user32", SetLastError=true)]
    private static extern uint SendInput(uint count, Input[] input, int size);
    public static bool Write(string text) {
        var events = new Input[text.Length * 2];
        for (int i = 0; i < text.Length; i++) {
            events[i * 2].Type = events[i * 2 + 1].Type = 1;
            events[i * 2].Data.Keyboard.Character = events[i * 2 + 1].Data.Keyboard.Character = text[i];
            events[i * 2].Data.Keyboard.Flags = 4;
            events[i * 2 + 1].Data.Keyboard.Flags = 6;
        }
        return SendInput((uint)events.Length, events, Marshal.SizeOf(typeof(Input))) == events.Length;
    }
}
'@

function ChromeFor([string]$Role) {
    (WindowFor $Role).FindFirst($desc,
        [System.Windows.Automation.PropertyCondition]::new($uia::NameProperty,'TwinPlay 播放控件'))
}
function Visible($Item) {
    $Item -and -not $Item.Current.IsOffscreen -and -not $Item.Current.BoundingRectangle.IsEmpty
}
function Widget([string]$Role,[string]$Id) {
    $layer = ChromeFor $Role
    if ($layer) { Control $layer $Id }
}
function Present([string]$Role,[string]$Id) {
    $item = Widget $Role $Id
    if (Visible $item) { $item }
}
function ClickWidget([string]$Role,[string]$Id) {
    $item = Until { Present $Role $Id } "$Role $Id"
    if (-not $item.Current.IsEnabled) { throw "$Role $Id is disabled" }
    $item.GetCurrentPattern($invoke).Invoke()
}
function WindowPid([IntPtr]$Handle) {
    [uint32]$windowProcess = 0
    $null = [TwinPlayAcceptanceWindow]::GetWindowThreadProcessId($Handle,[ref]$windowProcess)
    $windowProcess
}
function Hit([int]$X,[int]$Y) {
    $point = New-Object TwinPlayAcceptanceWindow+Point
    $point.X = $X
    $point.Y = $Y
    [TwinPlayAcceptanceWindow]::WindowFromPoint($point)
}
function CheckHit([string]$Role,[int]$X,[int]$Y) {
    if ((WindowPid (Hit $X $Y)) -ne (ProcessFor $Role).Id) { throw "$Role input at $X,$Y would hit another process." }
}
function Activate([string]$Role) {
    $owner = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
    $expected = (ProcessFor $Role).Id
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        if ((WindowPid ([TwinPlayAcceptanceWindow]::GetForegroundWindow())) -eq $expected) { return }
        $null = [TwinPlayAcceptanceWindow]::SetForegroundWindow($owner)
        Start-Sleep -Milliseconds 130
        if ((WindowPid ([TwinPlayAcceptanceWindow]::GetForegroundWindow())) -eq $expected) { return }
        $flags = 0x0013 # SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE
        $null = [TwinPlayAcceptanceWindow]::SetWindowPos($owner, [IntPtr](-1), 0, 0, 0, 0, $flags)
        try {
            $rect = Rectangle $Role
            $x = $rect.Left + 35
            $y = $rect.Top + 22
            if ((WindowPid (Hit $x $y)) -eq $expected) {
                [void][TwinPlayAcceptanceWindow]::SetCursorPos($x,$y)
                CheckHit $Role $x $y
                [TwinPlayAcceptanceWindow]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
                [TwinPlayAcceptanceWindow]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
            }
        } finally {
            $null = [TwinPlayAcceptanceWindow]::SetWindowPos($owner, [IntPtr](-2), 0, 0, 0, 0, $flags)
        }
        Start-Sleep -Milliseconds 300
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "$Role did not own the foreground after the guarded activation attempts."
}
function ClickPoint([string]$Role,[int]$X,[int]$Y,[int]$Count=1) {
    CheckHit $Role $X $Y
    [void][TwinPlayAcceptanceWindow]::SetCursorPos($X,$Y)
    for ($index=0; $index -lt $Count; $index++) {
        [TwinPlayAcceptanceWindow]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
        [TwinPlayAcceptanceWindow]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
        Start-Sleep -Milliseconds 85
    }
}
function PhysicalButton([string]$Role,[string]$Id) {
    Activate $Role
    $bounds = (Until { Present $Role $Id } "$Role $Id").Current.BoundingRectangle
    ClickPoint $Role ([int]($bounds.Left + $bounds.Width/2)) ([int]($bounds.Top + $bounds.Height/2))
}
function NativeKey([string]$Role,[byte]$VirtualKey,[int]$Repeats=1) {
    if ((WindowPid ([TwinPlayAcceptanceWindow]::GetForegroundWindow())) -ne (ProcessFor $Role).Id) {
        throw "$Role does not have keyboard focus."
    }
    try {
        for ($index=0; $index -lt $Repeats; $index++) {
            [TwinPlayAcceptanceWindow]::keybd_event($VirtualKey,0,0,[UIntPtr]::Zero)
            if ($Repeats -gt 1) { Start-Sleep -Milliseconds 65 }
        }
    } finally { [TwinPlayAcceptanceWindow]::keybd_event($VirtualKey,0,2,[UIntPtr]::Zero) }
}
function Surface([string]$Role,[int]$Count=1) {
    Activate $Role
    Start-Sleep -Milliseconds 520
    $rect = Rectangle $Role
    ClickPoint $Role ([int](($rect.Left + $rect.Right)/2)-55) ([int](($rect.Top + $rect.Bottom)/2)) $Count
}
function MovePointer([string]$Role) {
    $rect = Rectangle $Role
    $x = [int](($rect.Left + $rect.Right)/2)-95
    $y = [int](($rect.Top + $rect.Bottom)/2)-35
    CheckHit $Role $x $y
    [void][TwinPlayAcceptanceWindow]::SetCursorPos($x-23,$y+8)
    Start-Sleep -Milliseconds 40
    [void][TwinPlayAcceptanceWindow]::SetCursorPos($x,$y)
}
function Position([string]$Role) {
    $seek = Widget $Role SeekVideo
    if ($seek) { $seek.GetCurrentPattern($range).Current.Value } else { [double]::NaN }
}
function Drag([string]$Role,[double]$Seconds,[switch]$Hold) {
    Activate $Role
    MovePointer $Role
    $item = Until { Present $Role SeekVideo } "$Role seek overlay"
    $geometry = $item.Current.BoundingRectangle
    $limits = $item.GetCurrentPattern($range).Current
    $ratio = $Seconds / $limits.Maximum
    $margin = $geometry.Height * 0.38
    $y = [int]($geometry.Top + $geometry.Height / 2)
    $x = [int]($geometry.Left + $margin + $ratio * ($geometry.Width - $margin * 2))
    $start = [int]($geometry.Left + $geometry.Width / 3)
    CheckHit $Role $start $y
    CheckHit $Role $x $y
    [void][TwinPlayAcceptanceWindow]::SetCursorPos($start,$y)
    [TwinPlayAcceptanceWindow]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    try {
        foreach ($step in 1..8) {
            [void][TwinPlayAcceptanceWindow]::SetCursorPos([int]($start + ($x - $start) * $step / 8),$y)
            Start-Sleep -Milliseconds 40
        }
        if ($Hold) {
            Start-Sleep -Milliseconds 2300
            if (-not (Present $Role SeekVideo)) { throw "Seek bar disappeared while dragging." }
        }
    } finally { [TwinPlayAcceptanceWindow]::mouse_event(4,0,0,0,[UIntPtr]::Zero) }
}
function Record([string]$Label,$Data) {
    [ordered]@{label=$Label;utc=[DateTimeOffset]::UtcNow.ToString('o');data=$Data} |
        ConvertTo-Json -Depth 7 -Compress | Add-Content -LiteralPath (Join-Path $runDirectory 'observations.jsonl') -Encoding UTF8
}
function RecordPair([string]$Label) {
    $data = [ordered]@{}
    foreach ($role in 'host','guest') {
        $seek = (Widget $role SeekVideo).GetCurrentPattern($range).Current
        $data[$role] = [ordered]@{utc=[DateTimeOffset]::UtcNow.ToString('o'); mediaSeconds=$seek.Value; duration=$seek.Maximum}
    }
    Record $Label $data
    $data
}
function PairAt([double]$Seconds,[double]$Tolerance=.29,[double]$Adjustment=0) {
    $null = Until { [Math]::Abs((Position host)-$Seconds) -le $Tolerance -and
        [Math]::Abs((Position guest)-$Seconds-$Adjustment) -le $Tolerance } "host and guest at $Seconds" 20
}
function Desktop([string]$Role,[string]$Name) {
    Activate $Role
    Start-Sleep -Milliseconds 220
    $rect = Rectangle $Role
    $work = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $inset = if ($rect.Left -eq $work.Left -and $rect.Top -eq $work.Top -and $rect.Right -eq $work.Right -and
        $rect.Bottom -eq $work.Bottom) { 0 } else { 12 }
    $bitmap = [Drawing.Bitmap]::new($rect.Right-$rect.Left-2*$inset,$rect.Bottom-$rect.Top-2*$inset)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen($rect.Left+$inset,$rect.Top+$inset,0,0,$bitmap.Size)
        $bitmap.Save((Join-Path $runDirectory "$Role-$Name.png"),[Drawing.Imaging.ImageFormat]::Png)
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function MenuChoice([string]$Role,[string]$Id,[string]$Name) {
    ClickWidget $Role $Id
    $item = Until { NamedMenuItem $Role $Name } "$Role $Name menu item"
    $item.GetCurrentPattern($invoke).Invoke()
}
function FileDialog([string]$Role,[string]$Title,[string]$Path) {
    $owner = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
    $handle = Until {
        $window = [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title)
        if ($window -ne [IntPtr]::Zero) { $window }
    } "owned dialog $Title"
    $dialog = $uia::FromHandle($handle)
    $field = Until {
        $dialog.FindAll($desc,[System.Windows.Automation.Condition]::TrueCondition) |
            Where-Object { $_.Current.AutomationId -eq '1148' -and $_.Current.ClassName -eq 'Edit' -and (Visible $_) } |
            Select-Object -First 1
    } 'file name editor initialized'
    $null = [TwinPlayAcceptanceWindow]::SetForegroundWindow($handle)
    Activate $Role
    $bounds = $field.Current.BoundingRectangle
    ClickPoint $Role ([int]($bounds.Left + $bounds.Width/2)) ([int]($bounds.Top + $bounds.Height/2))
    if ([TwinPlayAcceptanceWindow]::GetForegroundWindow() -ne $handle) { throw "Expected foreground file dialog $Title" }
    [TwinPlayAcceptanceWindow]::keybd_event(17,0,0,[UIntPtr]::Zero)
    try { NativeKey $Role 65 } finally { [TwinPlayAcceptanceWindow]::keybd_event(17,0,2,[UIntPtr]::Zero) }
    if (-not [CinemaFileInput]::Write($Path)) { throw "Could not enter file path in $Title" }
    NativeKey $Role 13
    $null = Until { [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title) -eq [IntPtr]::Zero } "closed dialog $Title"
}
