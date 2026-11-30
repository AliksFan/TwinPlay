using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TwinPlay
{
    // Native player HWNDs paint above the owner's WPF visuals. An owned layered
    // window keeps one WPF control tree above both presenters, with no taskbar entry.
    internal sealed class PlaybackOverlay
    {
        private readonly Window owner;
        private readonly FrameworkElement area;
        private readonly Window layer;
        private bool enabled;
        private bool layoutPending;

        public PlaybackOverlay(Window owner, FrameworkElement area, FrameworkElement content)
        {
            this.owner = owner;
            this.area = area;
            layer = new Window
            {
                Title = "TwinPlay 播放控件",
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = true,
                Background = System.Windows.Media.Brushes.Transparent,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                ShowActivated = false,
                UseLayoutRounding = true,
                FontFamily = owner.FontFamily,
                FontSize = owner.FontSize,
                Foreground = owner.Foreground,
                Resources = owner.Resources,
                Content = content
            };
            owner.LocationChanged += delegate { QueueLayout(); };
            owner.StateChanged += delegate { QueueLayout(); };
            owner.DpiChanged += delegate { QueueLayout(); };
            area.SizeChanged += delegate { QueueLayout(); };
        }

        public Window Window { get { return layer; } }

        public void SetEnabled(bool value)
        {
            enabled = value;
            if (enabled)
                QueueLayout();
            else if (layer.IsVisible)
                layer.Hide();
        }

        private void QueueLayout()
        {
            if (!enabled || layoutPending)
                return;
            layoutPending = true;
            owner.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateLayout));
        }

        private void UpdateLayout()
        {
            layoutPending = false;
            if (!enabled || !area.IsVisible || owner.WindowState == WindowState.Minimized ||
                area.ActualWidth <= 0 || area.ActualHeight <= 0)
                return;
            if (layer.Owner == null)
                layer.Owner = owner;
            var handle = new WindowInteropHelper(layer).EnsureHandle();
            MoveToVideo(handle);
            if (!layer.IsVisible)
            {
                layer.Show();
                MoveToVideo(handle);
            }
        }

        private void MoveToVideo(IntPtr handle)
        {
            var first = area.PointToScreen(new Point());
            var last = area.PointToScreen(new Point(area.ActualWidth, area.ActualHeight));
            int left = (int)Math.Round(first.X);
            int top = (int)Math.Round(first.Y);
            SetWindowPos(handle, IntPtr.Zero, left, top, (int)Math.Round(last.X) - left,
                (int)Math.Round(last.Y) - top, 0x0014); // SWP_NOACTIVATE | SWP_NOZORDER
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    }
}
