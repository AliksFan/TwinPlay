using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

internal static class ControlTransitionProbe
{
    [STAThread]
    private static int Main(string[] args)
    {
        try { Probe(args); return 0; }
        catch(Exception e) {
            while (e != null) {
                Console.Error.WriteLine(e.GetType().FullName);
                try { Console.Error.WriteLine(e.Message); } catch {}
                e = e.InnerException;
            }
            return 1;
        }
    }
    private static void Probe(string[] args)
    {
        var player = Assembly.LoadFrom(args[0]).GetType("TwinPlay.RoomPlayer", true);
        var move = player.GetMethod("MoveControlBar", BindingFlags.Static | BindingFlags.NonPublic);
        var duration = (Duration)player.GetField("ControlsTransition", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        var top = new Grid();
        var bottom = new Grid();
        var topOffset = new TranslateTransform();
        var bottomOffset = new TranslateTransform();
        top.RenderTransform = topOffset;
        bottom.RenderTransform = bottomOffset;
        var content = new Grid();
        content.Children.Add(top);
        content.Children.Add(bottom);
        var window = new Window { Content=content, ShowActivated=false, ShowInTaskbar=false, Left=-30000, Top=-30000, Width=2, Height=2, Opacity=0 };
        window.Show();
        WaitFor(() => top.IsLoaded, "load");
        int completed = 0;
        var clock = Stopwatch.StartNew();
        Action<bool> change = visible =>
        {
            move.Invoke(null, new object[] { top, topOffset, -8d, visible, true, null });
            move.Invoke(null, new object[] { bottom, bottomOffset, 8d, visible, true, new Action(() => completed++) });
        };
        change(false);
        WaitFor(() => top.Opacity < .96 && top.Opacity > .08 && bottom.Opacity < .96 && bottom.Opacity > .08, "hide intermediate");
        if (topOffset.Y >= 0 || bottomOffset.Y <= 0)
            throw new Exception("Top and bottom offsets must head in opposite directions");
        double reversedOpacity = top.Opacity;
        double reversedOffset = topOffset.Y;
        double reversedAt = clock.Elapsed.TotalMilliseconds;
        change(true);
        if (Math.Abs(top.Opacity - reversedOpacity) > .01 || Math.Abs(topOffset.Y - reversedOffset) > .1)
            throw new Exception("Transition snapped when reversed");
        WaitFor(() => top.Opacity > reversedOpacity+.02 && topOffset.Y > reversedOffset+.15, "show intermediate");
        WaitFor(() => top.Opacity == 1 && topOffset.Y == 0 && bottom.Opacity == 1 && bottomOffset.Y == 0 && completed >= 1, "show completion");
        change(false);
        WaitFor(() => top.Opacity == 0 && topOffset.Y == -8 && bottom.Opacity == 0 && bottomOffset.Y == 8 && completed >= 2, "hide completion");
        Console.WriteLine("Duration={0} ms; reverse at t={1:0.0} ms, opacity={2:0.000}, top offset={3:0.000} DIP; both bars returned continuously then fully faded to opposite 8 DIP endpoints.", duration.TimeSpan.TotalMilliseconds, reversedAt, reversedOpacity, reversedOffset); window.Close();
    }

    private static void WaitFor(Func<bool> condition, string stage)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.ElapsedMilliseconds > 500)
                throw new TimeoutException("No expected WPF animation sample: "+stage);
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(2);
        }
    }
}
