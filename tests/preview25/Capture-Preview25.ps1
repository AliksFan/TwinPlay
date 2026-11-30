Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Preview25Capture
{
    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] static extern IntPtr GetTopWindow(IntPtr parent);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, uint attr, out int value, int size);

    public static bool IsUncovered(IntPtr target, uint expected)
    {
        Rect bounds;
        uint process;
        if (GetWindowThreadProcessId(target, out process) == 0 || process != expected || !GetWindowRect(target, out bounds))
            return false;
        for (IntPtr other = GetTopWindow(IntPtr.Zero); other != IntPtr.Zero; other = GetWindow(other, 2))
        {
            if (other == target)
                return true;
            if (!IsWindowVisible(other) || IsIconic(other))
                continue;
            int cloaked;
            if (DwmGetWindowAttribute(other, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                continue;
            Rect candidate;
            if (!GetWindowRect(other, out candidate) || candidate.Left >= bounds.Right || candidate.Top >= bounds.Bottom ||
                candidate.Right <= bounds.Left || candidate.Bottom <= bounds.Top)
                continue;
            GetWindowThreadProcessId(other, out process);
            if (process != expected)
                return false;
        }
        return false;
    }
}
'@

function Desktop([string]$Role,[string]$Name) {
    Activate $Role
    Start-Sleep -Milliseconds 200
    $handle=[IntPtr](WindowFor $Role).Current.NativeWindowHandle
    $bounds=Rectangle $Role
    $uncovered=[Preview25Capture]::IsUncovered($handle,[uint32]$session.processes.$Role.id)
    foreach($column in 1..11) {
        if (!$uncovered) { break }
        foreach($row in 1..11) {
            $x=[int]($bounds.Left+($bounds.Right-$bounds.Left)*$column/12)
            $y=[int]($bounds.Top+($bounds.Bottom-$bounds.Top)*$row/12)
            if (!(OwnedPoint $Role $x $y)) { $uncovered=$false; break }
        }
    }
    if ($uncovered) {
        ShotWindow $handle "$Role-$Name" -Desktop
    } else {
        Capture $Role $Name
        Record 'separate owned-window capture due to overlap' @{role=$Role;name=$Name}
    }
}

function CaptureDialog([string]$Role,[IntPtr]$Handle,[string]$Name) {
    $expected=[uint32]$session.processes.$Role.id
    if ((WindowPid $Handle) -ne $expected) { throw "Unexpected dialog owner for $Name" }
    ShotWindow $Handle "$Role-$Name"
}
function PlaceTestPair {
    $area=[Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $half=[int]($area.Width/2)
    foreach ($role in 'host','guest') {
        $null=Rectangle $role
        $handle=[IntPtr](WindowFor $role).Current.NativeWindowHandle
        $x=if ($role -eq 'host') { $area.Left+12 } else { $area.Left+$half+12 }
        if (![TwinPlayAcceptanceWindow]::MoveWindow($handle,$x,$area.Top+12,$half-24,$([Math]::Min($area.Height-42,760)),$true)) {
            throw "Could not position the assigned $role window"
        }
    }
    Start-Sleep -Milliseconds 360
}
