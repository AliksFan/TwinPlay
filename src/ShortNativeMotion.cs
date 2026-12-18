using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace TwinPlay
{
    internal sealed class ShortNativeMotion
    {
        private readonly TranslateTransform transform = new TranslateTransform();
        private HwndHost moving;
        private object originalTransform;
        private int lastOffset, lastWidth, lastHeight;

        public void Position(HwndHost view, FrameworkElement viewport, double y)
        {
            if (view.Handle == IntPtr.Zero || !viewport.IsVisible || viewport.ActualHeight <= 0)
                return;
            if (moving != view)
            {
                Reset();
                moving = view;
                originalTransform = moving.ReadLocalValue(UIElement.RenderTransformProperty);
                moving.RenderTransform = transform;
            }
            transform.Y = y;
            moving.UpdateWindowPos();

            var pixels = VisualTreeHelper.GetDpi(viewport);
            int width = (int)Math.Round(viewport.ActualWidth * pixels.DpiScaleX);
            int height = (int)Math.Round(viewport.ActualHeight * pixels.DpiScaleY);
            int offset = (int)Math.Round(y * pixels.DpiScaleY);
            if (offset == lastOffset && width == lastWidth && height == lastHeight)
                return;
            lastOffset = offset;
            lastWidth = width;
            lastHeight = height;
            int first = Math.Max(0, -offset);
            int last = Math.Max(first, Math.Min(height, height - offset));
            var region = CreateRectRgn(0, first, width, last);
            // HwndHost follows the translated location, but WPF doesn't clip its child HWND.
            if (region != IntPtr.Zero && SetWindowRgn(moving.Handle, region, true) == 0)
                DeleteObject(region);
        }

        public void Reset()
        {
            if (moving == null)
                return;
            if (originalTransform == DependencyProperty.UnsetValue)
                moving.ClearValue(UIElement.RenderTransformProperty);
            else
                moving.SetValue(UIElement.RenderTransformProperty, originalTransform);
            if (moving.Handle != IntPtr.Zero)
            {
                moving.UpdateWindowPos();
                SetWindowRgn(moving.Handle, IntPtr.Zero, true);
            }
            moving = null;
            originalTransform = null;
            lastWidth = lastHeight = 0;
        }

        [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr region);
    }
}
