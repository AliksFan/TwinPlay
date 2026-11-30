param(
    [Parameter(Mandatory)][string]$SessionFile,
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..')
)
. (Join-Path $BaselineRoot 'evidence/preview22-cinema/CinemaUi.ps1') $SessionFile

function Rectangle([string]$Role) {
    $window = WindowFor $Role
    $visual = $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern)
    if ($visual.Current.WindowVisualState -eq [Windows.Automation.WindowVisualState]::Minimized) {
        $visual.SetWindowVisualState([Windows.Automation.WindowVisualState]::Normal)
    }
    $rect=New-Object TwinPlayAcceptanceWindow+Rect
    $handle=[IntPtr]$window.Current.NativeWindowHandle
    if (![TwinPlayAcceptanceWindow]::GetWindowRect($handle,[ref]$rect) -or
        $rect.Right-$rect.Left -lt 300 -or $rect.Bottom-$rect.Top -lt 200) {
        throw "No usable rectangle for the assigned $Role TwinPlay window"
    }
    $rect
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class TwinPlayTestFocus
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint current, uint other, bool attach);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    public static bool Raise(IntPtr target, uint expected)
    {
        uint pid;
        uint previous = GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        if (pid == expected) return true;
        uint owner = GetWindowThreadProcessId(target, out pid);
        if (pid != expected || owner == 0) return false;
        uint current = GetCurrentThreadId();
        bool attachedPrevious = previous != 0 && previous != current && AttachThreadInput(current, previous, true);
        bool attachedOwner = owner != previous && owner != current && AttachThreadInput(current, owner, true);
        try
        {
            BringWindowToTop(target);
            SetForegroundWindow(target);
        }
        finally
        {
            if (attachedOwner) AttachThreadInput(current, owner, false);
            if (attachedPrevious) AttachThreadInput(current, previous, false);
        }
        GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        return pid == expected;
    }
}
'@

function Activate([string]$Role) {
    $handle = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
    $process = (ProcessFor $Role).Id
    $null = Rectangle $Role
    $null = Until { [TwinPlayTestFocus]::Raise($handle,[uint32]$process) } "$Role owns foreground" 8
}

function OwnedPoint([string]$Role,[int]$X,[int]$Y) {
    $hit = Hit $X $Y
    $expected = $session.processes.$Role.id
    $reported = WindowPid $hit
    if ($reported -eq $expected) { return $true }
    $owner = [TwinPlayAcceptanceWindow]::GetAncestor($hit,3)
    if ((WindowPid $owner) -ne $expected) { return $false }
    $renderer = Get-Process -Id $reported -ErrorAction SilentlyContinue
    return $renderer -and $renderer.ProcessName -eq 'msedgewebview2'
}

function MovePointer([string]$Role) {
    $bounds = Rectangle $Role
    $x = [int](($bounds.Left+$bounds.Right)/2)-95
    $y = [int](($bounds.Top+$bounds.Bottom)/2)-35
    foreach ($point in @(@($x,$y),@(($bounds.Left+32),($bounds.Top+55)),@(($bounds.Right-32),($bounds.Bottom-85)))) {
        if (OwnedPoint $Role $point[0] $point[1]) {
            $nearby = $point[0]-6
            if (OwnedPoint $Role $nearby $point[1]) {
                [void][TwinPlayAcceptanceWindow]::SetCursorPos($nearby,$point[1])
                Start-Sleep -Milliseconds 60
            }
            [void][TwinPlayAcceptanceWindow]::SetCursorPos($point[0],$point[1])
            return
        }
    }
    Activate $Role
    NativeKey $Role 9
}

function Capture([string]$Role,[string]$Name) {
    Start-Sleep -Milliseconds 200
    $expected = (ProcessFor $Role).Id
    $handle = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
    if ((WindowPid $handle) -ne $expected) { throw "Unexpected window for $Role screenshot" }
    ShotWindow $handle "$Role-$Name"
    $layer = ChromeFor $Role
    if ($layer) {
        $controls = [IntPtr]$layer.Current.NativeWindowHandle
        if ((WindowPid $controls) -ne $expected) { throw "Unexpected overlay for $Role screenshot" }
        ShotWindow $controls "$Role-$Name-controls"
    }
}

function FileDialog([string]$Role,[string]$Title,[string]$Path) {
    $owner = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
    $dialog = Until {
        $handle = [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title)
        if ($handle -ne [IntPtr]::Zero) { $handle }
    } "$Role owned dialog $Title"
    if ((WindowPid $dialog) -ne $session.processes.$Role.id) { throw "$Title is not owned by the test process" }
    if (![TwinPlayAcceptanceWindow]::SubmitFileDialog($dialog,$Path)) { throw "Could not submit $Title" }
    $null=Until { [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title) -eq [IntPtr]::Zero } "closed $Title" 25
}
