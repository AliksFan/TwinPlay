using System;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

internal static class ChatWpfPointer
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo ActiveSource = typeof(MouseDevice).GetField("_inputSource", Hidden);
    private static readonly FieldInfo Position = typeof(MouseDevice).GetField("_lastPosition", Hidden);

    public static void Drag(FrameworkElement root, FrameworkElement handle, UIElement capture, Point down, Point end)
    {
        var target = root.InputHitTest(down) as UIElement;
        if (target == null || target != handle && !handle.IsAncestorOf(target))
            throw new InvalidOperationException("Drag handle missed at " + down + ": " + target);

        var source = (HwndSource)PresentationSource.FromVisual(root);
        var provider = typeof(HwndSource).GetMethod("GetInputProvider", Hidden)
            .Invoke(source, new object[] { typeof(MouseDevice) });
        var active = provider.GetType().GetField("_active", Hidden);
        var wasActive = (bool)active.GetValue(provider);
        // A native capture in the inactive desktop cannot initialize from GetCursorPos.
        // The synthetic report below has already supplied the position that fallback needs.
        active.SetValue(provider, true);
        try
        {
            SetPosition(root, down);
            target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            });
            if (Mouse.Captured != capture)
                throw new InvalidOperationException("The production drag handler did not capture the pointer.");

            var midpoint = down + (end - down) * .5;
            if (Math.Abs(midpoint.X - down.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(midpoint.Y - down.Y) < SystemParameters.MinimumVerticalDragDistance)
                midpoint.X += SystemParameters.MinimumHorizontalDragDistance + 2;
            SetPosition(root, midpoint);
            Move(capture);
            SetPosition(root, end);
            Move(capture);
            capture.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseUpEvent
            });
            if (Mouse.Captured == capture)
                throw new InvalidOperationException("The production drag handler did not release capture.");
            root.UpdateLayout();
        }
        finally
        {
            active.SetValue(provider, wasActive);
        }
    }

    private static void SetPosition(FrameworkElement root, Point point)
    {
        // WPF's event coordinates come from its last device report. Seed that cache only
        // inside the isolated process; do not move or query the desktop pointer.
        var mouse = Mouse.PrimaryDevice;
        var source = (HwndSource)PresentationSource.FromVisual(root);
        var origin = ((System.Windows.Media.Visual)source.RootVisual).PointToScreen(new Point());
        var screen = root.PointToScreen(point);
        var field = ActiveSource.FieldType.GetConstructor(Hidden | BindingFlags.Public, null,
            new[] { typeof(PresentationSource) }, null);
        ActiveSource.SetValue(mouse, field.Invoke(new object[] { source }));
        Position.SetValue(mouse, new Point(Math.Round(screen.X - origin.X), Math.Round(screen.Y - origin.Y)));
        if ((mouse.GetPosition(root) - point).Length > 1)
            throw new InvalidOperationException("Managed pointer coordinates differ from the requested point.");
    }

    private static void Move(UIElement capture)
    {
        capture.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
        {
            RoutedEvent = Mouse.MouseMoveEvent
        });
    }
}
