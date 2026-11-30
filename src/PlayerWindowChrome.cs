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

namespace TwinPlay
{
    internal sealed class PlayerWindowChrome
    {
        private static readonly Thickness ResizeBorder = new Thickness(7);
        private static readonly Geometry MaximizeIcon = Geometry.Parse("M2,2 H12 V12 H2 Z");
        private static readonly Geometry RestoreIcon = Geometry.Parse("M4,4 V1 H13 V10 H10 M1,4 H10 V13 H1 Z");
        private readonly Window window;
        private readonly Grid videoArea;
        private readonly Grid overlaySurface;
        private readonly StackPanel commands;
        private readonly Button maximize;
        private readonly Path maximizeIcon;
        private readonly WindowChrome frame;
        private Point? dragStart;
        private WindowState beforeFullscreen;

        public PlayerWindowChrome(Window window, Grid videoArea, Grid overlaySurface)
        {
            this.window = window;
            this.videoArea = videoArea;
            this.overlaySurface = overlaySurface;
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
                var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
                source.AddHook(WindowMessage);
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
            // Windows must receive edge input before either native video presenter or the overlay.
            videoArea.Margin = !Fullscreen && !maximized ? ResizeBorder : new Thickness(0);
            commands.Visibility = Fullscreen ? Visibility.Collapsed : Visibility.Visible;
            maximizeIcon.Data = maximized ? RestoreIcon : MaximizeIcon;
            string label = maximized ? "还原窗口" : "最大化窗口";
            AutomationProperties.SetName(maximize, label);
            maximize.ToolTip = label;
        }

        private IntPtr WindowMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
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
        private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    }
}
