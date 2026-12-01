using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class TwinPlayPreview28Desktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, Width, Height, XCount, YCount, Fill, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode,
        uint flags, uint access, IntPtr attributes);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SwitchDesktop(IntPtr desktop);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string exe, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string directory,
        ref StartupInfo startup, out ProcessInfo process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint timeout);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public static uint Run(string exe, string command, uint timeout, bool physicalInput)
    {
        var name = "TwinPlayPreview28-" + Guid.NewGuid().ToString("N");
        var desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x01FF, IntPtr.Zero);
        if (desktop == IntPtr.Zero)
            throw new Win32Exception();

        IntPtr previous = IntPtr.Zero;
        bool switched = false;
        try
        {
            if (physicalInput)
            {
                previous = OpenInputDesktop(0, false, 0x0100);
                if (previous == IntPtr.Zero)
                    throw new Win32Exception();
                switched = SwitchDesktop(desktop);
                if (!switched)
                    throw new Win32Exception();
            }

            var startup = new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)), Desktop = @"WinSta0\" + name };
            ProcessInfo child;
            if (!CreateProcess(exe, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, false,
                0x08000000, IntPtr.Zero, null, ref startup, out child))
                throw new Win32Exception();

            try
            {
                var status = WaitForSingleObject(child.Process, timeout);
                if (status == 258)
                {
                    TerminateProcess(child.Process, 124);
                    WaitForSingleObject(child.Process, 5000);
                    throw new TimeoutException("Preview.28 acceptance exceeded its deadline.");
                }
                if (status != 0)
                    throw new Win32Exception();
                uint code;
                if (!GetExitCodeProcess(child.Process, out code))
                    throw new Win32Exception();
                return code;
            }
            finally
            {
                CloseHandle(child.Thread);
                CloseHandle(child.Process);
            }
        }
        finally
        {
            if (switched)
                SwitchDesktop(previous);
            if (previous != IntPtr.Zero)
                CloseDesktop(previous);
            CloseDesktop(desktop);
        }
    }
}
