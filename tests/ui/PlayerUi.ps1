param([Parameter(Mandatory)][string]$SessionFile)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
if (-not ('TwinPlayAcceptanceWindow' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class TwinPlayAcceptanceWindow {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr window, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    delegate bool EnumerateWindow(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumerateWindow callback, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr window, EnumerateWindow callback, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr window, int id);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr window, uint message,
        IntPtr argument, string text, uint options, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr argument, IntPtr data);
    public static IntPtr FindOwnedDialog(IntPtr owner, string title) {
        var found = IntPtr.Zero;
        EnumWindows((window, unused) => {
            if (GetAncestor(window, 3) != owner || window == owner) return true;
            var caption = new StringBuilder(160);
            GetWindowText(window, caption, caption.Capacity);
            if (caption.ToString() != title) return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }
    public static bool SubmitFileDialog(IntPtr dialog, string path) {
        var field = GetDlgItem(dialog, 1148);
        if (field == IntPtr.Zero) field = GetDlgItem(dialog, 1152);
        if (field == IntPtr.Zero) field = ChildByClass(dialog, "ComboBoxEx32");
        var edit = WindowClass(field) == "Edit" ? field : ChildByClass(field, "Edit");
        var button = GetDlgItem(dialog, 1);
        if (field == IntPtr.Zero || edit == IntPtr.Zero || button == IntPtr.Zero) return false;
        IntPtr result;
        return SendMessageTimeout(edit, 0x000c, IntPtr.Zero, path, 2, 1200, out result) != IntPtr.Zero &&
            result != IntPtr.Zero && PostMessage(dialog, 0x0111, new IntPtr(1), button);
    }
    static IntPtr ChildByClass(IntPtr parent, string expected) {
        if (parent == IntPtr.Zero) return IntPtr.Zero;
        var found = IntPtr.Zero;
        EnumChildWindows(parent, (window, unused) => {
            if (WindowClass(window) != expected) return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }
    static string WindowClass(IntPtr window) {
        var name = new StringBuilder(120);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }
}
'@
    $null = [TwinPlayAcceptanceWindow]::SetProcessDPIAware()
}
$session = Get-Content -Raw -LiteralPath $SessionFile | ConvertFrom-Json
$runDirectory = Split-Path -Parent (Resolve-Path -LiteralPath $SessionFile)
$uia = [System.Windows.Automation.AutomationElement]
$desc = [System.Windows.Automation.TreeScope]::Descendants
$children = [System.Windows.Automation.TreeScope]::Children
$invoke = [System.Windows.Automation.InvokePattern]::Pattern
$selection = [System.Windows.Automation.SelectionItemPattern]::Pattern
$range = [System.Windows.Automation.RangeValuePattern]::Pattern
$value = [System.Windows.Automation.ValuePattern]::Pattern

function Until([scriptblock]$Condition, [string]$Description, [double]$TimeoutSeconds = 10) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        $result = & $Condition
        if ($result) { return $result }
        Start-Sleep -Milliseconds 125
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $Description"
}

function ProcessFor([string]$Role) {
    $id = $session.processes.$Role.id
    $app = Get-Process -Id $id
    if ($app.Path -ne $session.exe -or (Get-FileHash -LiteralPath $app.Path).Hash -ne $session.exeSha256 -or
        $app.MainWindowHandle -eq [IntPtr]::Zero) {
        throw "Expected the candidate window for $Role"
    }
    $app
}

function WindowFor([string]$Role) {
    $app = ProcessFor $Role
    $window = $uia::FromHandle($app.MainWindowHandle)
    if ($window.Current.Name -eq 'TwinPlay') { return $window }
    SameProcessWindows $Role | Where-Object { $_.Current.Name -eq 'TwinPlay' } | Select-Object -First 1
}

function SameProcessWindows([string]$Role) {
    $id = (ProcessFor $Role).Id
    $uia::RootElement.FindAll($children, [System.Windows.Automation.PropertyCondition]::new($uia::ProcessIdProperty, $id))
}

function Control($Parent, [string]$Id) {
    $Parent.FindFirst($desc, [System.Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, $Id))
}

function Button([string]$Role, [string]$Id) {
    $item = Control (WindowFor $Role) $Id
    if (-not $item.Current.IsEnabled) { throw "$Role $Id is disabled" }
    $item.GetCurrentPattern($invoke).Invoke()
}

function NamedMenuItem([string]$Role, [string]$Name) {
    foreach ($window in SameProcessWindows $Role) {
        $named = $window.FindAll($desc, [System.Windows.Automation.PropertyCondition]::new($uia::NameProperty, $Name))
        foreach ($item in $named) {
            if ($item.Current.ControlType -eq [System.Windows.Automation.ControlType]::MenuItem -and
                -not $item.Current.BoundingRectangle.IsEmpty) {
                return $item
            }
        }
    }
}

function MenuList([string]$Role) {
    foreach ($window in SameProcessWindows $Role) {
        $items = $window.FindAll($desc, [System.Windows.Automation.PropertyCondition]::new(
            $uia::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem))
        $items | Where-Object { -not $_.Current.BoundingRectangle.IsEmpty } | ForEach-Object { $_.Current.Name }
    }
}

function Choose([string]$Role, [string]$Id, [string]$Name) {
    Button $Role $Id
    $item = Until { NamedMenuItem $Role $Name } "$Role $Name menu item"
    $item.GetCurrentPattern($invoke).Invoke()
}

function FileDialog([string]$Role, [string]$Title, [string]$Path) {
    $owner = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
    $dialogHandle = Until {
        $dialogWindow = [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner, $Title)
        if ($dialogWindow -ne [IntPtr]::Zero) { $dialogWindow }
    } "owned dialog $Title" 15
    if ([TwinPlayAcceptanceWindow]::SubmitFileDialog($dialogHandle, $Path)) {
        $null = Until { [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner, $Title) -eq [IntPtr]::Zero } "closed dialog $Title" 55
        return
    }
    $dialog = $uia::FromHandle($dialogHandle)
    $editType = [System.Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Edit)
    $entry = Until { $dialog.FindAll($desc, $editType) |
        Where-Object { $_.Current.Name -like '*文件名*' -or $_.Current.AutomationId -eq '1148' } |
        Select-Object -First 1 } 'file name editor'
    $entry.GetCurrentPattern($value).SetValue($Path)
    (Control $dialog '1').GetCurrentPattern($invoke).Invoke()
}

function Position([string]$Role) {
    (Control (WindowFor $Role) SeekVideo).GetCurrentPattern($range).Current.Value
}

function Seek([string]$Role, [double]$Seconds) {
    (Control (WindowFor $Role) SeekVideo).GetCurrentPattern($range).SetValue($Seconds)
}

function TimePair([string]$Label) {
    $data = [ordered]@{ label = $Label }
    foreach ($role in 'host','guest') {
        $seek = (Control (WindowFor $role) SeekVideo).GetCurrentPattern($range).Current
        $data[$role] = [ordered]@{
            utc = [DateTimeOffset]::UtcNow.ToString('o')
            mediaSeconds = $seek.Value; duration = $seek.Maximum
            rate = (Control (WindowFor $role) PlaybackRate).Current.Name
            skip = (Control (WindowFor $role) SkipIntro).Current.Name
            status = (Control (WindowFor $role) PlayerStatus).Current.Name
            media = (Control (WindowFor $role) MediaName).Current.Name
        }
    }
    $data | ConvertTo-Json -Compress | Add-Content -LiteralPath (Join-Path $runDirectory 'positions.jsonl') -Encoding utf8
    $data
}

function Activate([string]$Role) {
    $app = ProcessFor $Role
    $handle = $app.MainWindowHandle
    $null = [TwinPlayAcceptanceWindow]::SetForegroundWindow($handle)
    [uint32]$foregroundProcess = 0
    $null = [TwinPlayAcceptanceWindow]::GetWindowThreadProcessId([TwinPlayAcceptanceWindow]::GetForegroundWindow(), [ref]$foregroundProcess)
    if ($foregroundProcess -ne $app.Id) {
        $flags = 0x0013 # SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE
        $null = [TwinPlayAcceptanceWindow]::SetWindowPos($handle, [IntPtr](-1), 0, 0, 0, 0, $flags)
        try {
            $rect = Rectangle $Role
            TestOwnedClick $Role ($rect.Left + 140) ($rect.Top + 18)
        } finally {
            $null = [TwinPlayAcceptanceWindow]::SetWindowPos($handle, [IntPtr](-2), 0, 0, 0, 0, $flags)
        }
    }
    $null = Until {
        [uint32]$foregroundProcess = 0
        $null = [TwinPlayAcceptanceWindow]::GetWindowThreadProcessId([TwinPlayAcceptanceWindow]::GetForegroundWindow(), [ref]$foregroundProcess)
        $foregroundProcess -eq $app.Id
    } "$Role foreground" 3
}

function TestOwnedClick([string]$Role, [int]$X, [int]$Y, [int]$Count = 1) {
    $point = New-Object TwinPlayAcceptanceWindow+Point
    $point.X = $X
    $point.Y = $Y
    $hit = [TwinPlayAcceptanceWindow]::WindowFromPoint($point)
    $owner = [TwinPlayAcceptanceWindow]::GetAncestor($hit, 3)
    if ($owner -ne (ProcessFor $Role).MainWindowHandle) {
        throw "The test click at $X,$Y does not target $Role."
    }
    $null = [TwinPlayAcceptanceWindow]::SetCursorPos($X, $Y)
    for ($i = 0; $i -lt $Count; $i++) {
        [TwinPlayAcceptanceWindow]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
        [TwinPlayAcceptanceWindow]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 100
    }
}

function SendKey([string]$Role, [byte]$Key) {
    Activate $Role
    [TwinPlayAcceptanceWindow]::keybd_event($Key, 0, 0, [UIntPtr]::Zero)
    [TwinPlayAcceptanceWindow]::keybd_event($Key, 0, 2, [UIntPtr]::Zero)
}

function Rectangle([string]$Role) {
    $rect = New-Object TwinPlayAcceptanceWindow+Rect
    if (-not [TwinPlayAcceptanceWindow]::GetWindowRect((ProcessFor $Role).MainWindowHandle, [ref]$rect)) {
        throw "No $Role rectangle"
    }
    $rect
}

function VideoClick([string]$Role, [int]$Count = 1) {
    Activate $Role
    $rect = Rectangle $Role
    $window = WindowFor $Role
    $source = Control $window OpenVideo
    if ($source -and -not $source.Current.IsOffscreen) {
        $toolbar = (Control $window TogglePlay).Current.BoundingRectangle
        $sourceRect = $source.Current.BoundingRectangle
        $x = [int](($toolbar.Left + $sourceRect.Right) / 2)
        $y = [int](($toolbar.Top + $sourceRect.Bottom) / 2)
    } else {
        $x = [int](($rect.Left + $rect.Right) / 2)
        $y = [int](($rect.Top + $rect.Bottom) / 2)
    }
    TestOwnedClick $Role $x $y $Count
}

function Shot([string]$Role, [string]$Label, [switch]$Desktop) {
    if ($Desktop) { Activate $Role }
    ShotWindow (ProcessFor $Role).MainWindowHandle "$Role-$Label" -Desktop:$Desktop
}

function ShotWindow([IntPtr]$Handle, [string]$Label, [switch]$Desktop) {
    $rect = New-Object TwinPlayAcceptanceWindow+Rect
    if (-not [TwinPlayAcceptanceWindow]::GetWindowRect($Handle, [ref]$rect)) { throw "No rectangle for $Label" }
    $bitmap = [Drawing.Bitmap]::new($rect.Right - $rect.Left, $rect.Bottom - $rect.Top)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        if ($Desktop) {
            $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bitmap.Size)
        } else {
            $dc = $graphics.GetHdc()
            try {
                if (-not [TwinPlayAcceptanceWindow]::PrintWindow($handle, $dc, 2)) { throw 'PrintWindow failed' }
            } finally { $graphics.ReleaseHdc($dc) }
        }
        $bitmap.Save((Join-Path $runDirectory "$Label.png"), [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}
