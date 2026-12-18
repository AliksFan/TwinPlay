using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed class PlayerWindowChrome
    {
        private const int CornerPreferenceAttribute = 33;
        private const int BorderColorAttribute = 34;
        private const int DoNotRound = 1;
        private const int Round = 2;
        private static readonly Thickness ResizeBorder = new Thickness(7);
        private static readonly Geometry MaximizeIcon = Geometry.Parse("M2,2 H12 V12 H2 Z");
        private static readonly Geometry RestoreIcon = Geometry.Parse("M4,4 V1 H13 V10 H10 M1,4 H10 V13 H1 Z");
        private readonly Window window;
        private readonly Grid overlaySurface;
        private readonly StackPanel commands;
        private readonly Button maximize;
        private readonly Path maximizeIcon;
        private readonly Border resizeInput;
        private readonly WindowChrome frame;
        private readonly bool supportsNativeCorners = Environment.OSVersion.Version.Build >= 22000;
        private IntPtr handle;
        private bool regionResetPending;
        private bool clickThrough;
        private Point? dragStart;
        private WindowState beforeFullscreen;

        public PlayerWindowChrome(Window window, Window overlay, Grid overlaySurface)
        {
            this.window = window;
            this.overlaySurface = overlaySurface;
            resizeInput = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), BorderThickness = ResizeBorder,
                IsHitTestVisible = false, Visibility = Visibility.Collapsed
            };
            overlaySurface.Children.Insert(0, resizeInput);
            commands = (StackPanel)window.FindName("WindowCommands");
            maximize = (Button)window.FindName("MaximizeWindow");
            maximizeIcon = (Path)window.FindName("MaximizeWindowIcon");
            frame = new WindowChrome
            {
                CaptionHeight = 0, GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0), ResizeBorderThickness = ResizeBorder
            };
            WindowChrome.SetWindowChrome(window, frame);
            window.SourceInitialized += delegate
            {
                handle = new WindowInteropHelper(window).Handle;
                var source = HwndSource.FromHwnd(handle);
                source.AddHook(WindowMessage);
                if (supportsNativeCorners)
                {
                    int noOutline = unchecked((int)0xfffffffe); // DWMWA_COLOR_NONE
                    DwmSetWindowAttribute(handle, BorderColorAttribute, ref noOutline, sizeof(int));
                }
                UpdateFrame();
            };
            overlay.SourceInitialized += delegate
            {
                var source = HwndSource.FromHwnd(new WindowInteropHelper(overlay).Handle);
                source.AddHook(OverlayWindowMessage);
            };
            ((Button)window.FindName("MinimizeWindow")).Click += delegate { SystemCommands.MinimizeWindow(window); };
            maximize.Click += delegate
            {
                if (window.WindowState == WindowState.Maximized)
                    SystemCommands.RestoreWindow(window);
                else
                    SystemCommands.MaximizeWindow(window);
            };
            ((Button)window.FindName("CloseWindow")).Click += delegate { window.Close(); };
            window.StateChanged += delegate { UpdateFrame(); };
            overlaySurface.PreviewMouseMove += MoveCaption;
            overlaySurface.PreviewMouseLeftButtonUp += delegate { EndCaptionDrag(); };
            overlaySurface.LostMouseCapture += delegate { dragStart = null; };
            UpdateFrame();
        }

        public bool Fullscreen { get; private set; }
        public event Action CaptionDragStarted;

        public void SetOverlayClickThrough(bool enabled)
        {
            clickThrough = enabled;
            UpdateResizeInput();
        }

        public void SetFullscreen(bool enable)
        {
            Fullscreen = enable;
            if (enable)
            {
                beforeFullscreen = window.WindowState;
                window.WindowState = WindowState.Normal;
                WindowChrome.SetWindowChrome(window, null);
                window.ResizeMode = ResizeMode.NoResize;
                window.WindowState = WindowState.Maximized;
            }
            else
            {
                window.WindowState = WindowState.Normal;
                window.ResizeMode = ResizeMode.CanResize;
                WindowChrome.SetWindowChrome(window, frame);
                window.WindowState = beforeFullscreen;
            }
            UpdateFrame();
        }

        public bool FitVideo(double aspect)
        {
            NativeRect current;
            var monitor = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (Fullscreen || window.WindowState != WindowState.Normal || handle == IntPtr.Zero ||
                !GetWindowRect(handle, out current) || !GetMonitorInfo(MonitorFromWindow(handle, 2), ref monitor))
                return false;

            var work = monitor.Work;
            int availableWidth = work.Right - work.Left, availableHeight = work.Bottom - work.Top;
            var dpi = VisualTreeHelper.GetDpi(window);
            int minWidth = Math.Min(availableWidth, (int)Math.Ceiling(window.MinWidth * dpi.DpiScaleX));
            int minHeight = Math.Min(availableHeight, (int)Math.Ceiling(window.MinHeight * dpi.DpiScaleY));

            // Fit near the current size, expanding only as needed to satisfy the minimum dimensions.
            double preferredHeight = Math.Min(current.Bottom - current.Top, (current.Right - current.Left) / aspect);
            double minimumVideoHeight = Math.Max(minHeight, minWidth / aspect);
            double availableVideoHeight = Math.Min(availableHeight, availableWidth / aspect);
            double videoHeight = Math.Min(availableVideoHeight, Math.Max(preferredHeight, minimumVideoHeight));
            int width = Math.Max(minWidth, (int)Math.Round(videoHeight * aspect));
            int height = Math.Max(minHeight, (int)Math.Round(videoHeight));
            int x = Math.Max(work.Left, Math.Min(work.Right - width, (current.Left + current.Right - width) / 2));
            int y = Math.Max(work.Top, Math.Min(work.Bottom - height, (current.Top + current.Bottom - height) / 2));
            return SetWindowPos(handle, IntPtr.Zero, x, y, width, height, 0x0014); // SWP_NOACTIVATE | SWP_NOZORDER
        }

        public void BeginCaptionDrag(MouseButtonEventArgs args)
        {
            var position = args.GetPosition(overlaySurface);
            if (!Fullscreen && position.Y >= 0 && position.Y < 54 && overlaySurface.CaptureMouse())
                dragStart = position;
        }

        private void MoveCaption(object sender, MouseEventArgs args)
        {
            if (!dragStart.HasValue)
                return;
            var position = args.GetPosition(overlaySurface);
            if (Math.Abs(position.X - dragStart.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - dragStart.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            EndCaptionDrag();
            if (args.LeftButton != MouseButtonState.Pressed)
                return;
            var screen = overlaySurface.PointToScreen(position);
            int coordinates = unchecked((ushort)(int)screen.X | (ushort)(int)screen.Y << 16);
            if (CaptionDragStarted != null)
                CaptionDragStarted();
            // The shell owns the move loop, including restore-by-drag and Aero Snap.
            SendMessage(new WindowInteropHelper(window).Handle, 0x00A1, new IntPtr(2), new IntPtr(coordinates));
            args.Handled = true;
        }

        private void EndCaptionDrag()
        {
            if (!dragStart.HasValue)
                return;
            dragStart = null;
            overlaySurface.ReleaseMouseCapture();
        }

        private void UpdateFrame()
        {
            bool maximized = window.WindowState == WindowState.Maximized;
            if (supportsNativeCorners && handle != IntPtr.Zero)
            {
                int preference = Fullscreen || maximized ? DoNotRound : Round;
                DwmSetWindowAttribute(handle, CornerPreferenceAttribute, ref preference, sizeof(int));
                ReleaseWindowRegion();
            }
            UpdateResizeInput();
            commands.Visibility = Fullscreen ? Visibility.Collapsed : Visibility.Visible;
            maximizeIcon.Data = maximized ? RestoreIcon : MaximizeIcon;
            string label = maximized ? "还原窗口" : "最大化窗口";
            AutomationProperties.SetName(maximize, label);
            maximize.ToolTip = label;
        }

        private void UpdateResizeInput()
        {
            // Keep just the resize edge hit-testable when the official page handles the interior input.
            resizeInput.Visibility = clickThrough && !Fullscreen && window.WindowState == WindowState.Normal
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private IntPtr OverlayWindowMessage(IntPtr overlay, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (Fullscreen || window.WindowState != WindowState.Normal || handle == IntPtr.Zero)
                return IntPtr.Zero;
            if (message == 0x00A1 && wParam.ToInt32() >= 10 && wParam.ToInt32() <= 17) // WM_NCLBUTTONDOWN
            {
                // The overlay owns the hit point, while the shell sizes the actual player window.
                handled = true;
                return SendMessage(handle, 0x00A1, wParam, lParam);
            }
            if (message == 0x0020) // WM_SETCURSOR
            {
                // Native WPF resize cursors belong to the owner. The layered overlay has its own HWND.
                int hitCode = unchecked((short)lParam.ToInt64());
                int cursorId;
                switch (hitCode)
                {
                    case 10: case 11: cursorId = 32644; break; // IDC_SIZEWE
                    case 12: case 15: cursorId = 32645; break; // IDC_SIZENS
                    case 13: case 17: cursorId = 32642; break; // IDC_SIZENWSE
                    case 14: case 16: cursorId = 32643; break; // IDC_SIZENESW
                    default: return IntPtr.Zero;
                }
                SetCursor(LoadCursor(IntPtr.Zero, new IntPtr(cursorId)));
                handled = true;
                return new IntPtr(1);
            }
            if (message != 0x0084) // WM_NCHITTEST
                return IntPtr.Zero;
            var hit = SendMessage(handle, 0x0084, wParam, lParam);
            if (hit.ToInt32() >= 10 && hit.ToInt32() <= 17) // HTLEFT through HTBOTTOMRIGHT
            {
                handled = true;
                return hit;
            }
            return IntPtr.Zero;
        }

        private IntPtr WindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x0047) // WM_WINDOWPOSCHANGED
                ReleaseWindowRegion();
            if (message != 0x0024 || Fullscreen) // WM_GETMINMAXINFO
                return IntPtr.Zero;
            var monitor = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref monitor))
                return IntPtr.Zero;

            var limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            limits.MaxPosition = new NativePoint
            {
                X = monitor.Work.Left - monitor.Bounds.Left, Y = monitor.Work.Top - monitor.Bounds.Top
            };
            limits.MaxSize = new NativePoint
            {
                X = monitor.Work.Right - monitor.Work.Left, Y = monitor.Work.Bottom - monitor.Work.Top
            };
            var scale = VisualTreeHelper.GetDpi(window);
            limits.MinTrack.X = Math.Max(limits.MinTrack.X, (int)Math.Ceiling(window.MinWidth * scale.DpiScaleX));
            limits.MinTrack.Y = Math.Max(limits.MinTrack.Y, (int)Math.Ceiling(window.MinHeight * scale.DpiScaleY));
            Marshal.StructureToPtr(limits, lParam, false);
            handled = true;
            return IntPtr.Zero;
        }

        private void ReleaseWindowRegion()
        {
            if (!supportsNativeCorners || Fullscreen || window.WindowState != WindowState.Normal || regionResetPending)
                return;
            regionResetPending = true;
            // WPF installs a rectangular region on move or resize. Clear it after that message so DWM can round the window.
            window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                regionResetPending = false;
                NativeRect bounds;
                if (!Fullscreen && window.WindowState == WindowState.Normal && GetWindowRgnBox(handle, out bounds) != 0)
                    SetWindowRgn(handle, IntPtr.Zero, true);
            }));
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public NativePoint Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect Bounds, Work;
            public int Flags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr cursor);

        [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
        private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        private static extern int GetWindowRgnBox(IntPtr window, out NativeRect bounds);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    }
}
