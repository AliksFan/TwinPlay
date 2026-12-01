using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static class VolumeWpfProbe
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    private static int Main(string[] args)
    {
        using (var result = new StreamWriter(Path.Combine(args[1], "result.txt")))
        {
            try
            {
                CheckVolume(args[0], args[1], args[2], result);
                return 0;
            }
            catch (Exception error)
            {
                result.WriteLine(error);
                return 1;
            }
        }
    }

    private static void CheckVolume(string candidate, string output, string mode, TextWriter result)
    {
        Environment.SetEnvironmentVariable("TWINPLAY_LOG_DIR", Path.Combine(output, "logs"));
        Environment.SetEnvironmentVariable("TWINPLAY_PLAYLIST_DATA", Path.Combine(output, "playlist"));
        Environment.SetEnvironmentVariable("TWINPLAY_WEBVIEW_DATA", Path.Combine(output, "webview"));
        Environment.SetEnvironmentVariable("TWINPLAY_VLC_HOME",
            Path.Combine(Path.GetDirectoryName(candidate), "libvlc", "win-x64"));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var assembly = Assembly.LoadFrom(candidate);
        Window window;
        using (var xaml = assembly.GetManifestResourceStream("TwinPlay.MainWindow.xaml"))
            window = (Window)XamlReader.Load(xaml);
        window.ShowActivated = false;
        var controller = Activator.CreateInstance(assembly.GetType("TwinPlay.WindowController", true), window);
        var player = Field(controller, "player");
        var chrome = (Grid)window.FindName("MovieChrome");
        var speaker = (Button)window.FindName("AudioOptions");
        var flyout = (Border)window.FindName("VolumeFlyout");
        var slider = (Slider)window.FindName("AudioVolume");
        var label = (TextBlock)window.FindName("AudioVolumeLabel");
        try
        {
            window.Show();
            Wait(() => speaker.IsVisible && (double)Field(player, "duration") > 0, "decoder ready", 65);
            Method(player, "ShowPlaybackControls").Invoke(player, null);
            slider.Value = 60;
            speaker.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
            Require(!flyout.IsVisible, "Hover unexpectedly opens the flyout.");
            Click(speaker);
            Require(flyout.IsVisible && label.Text == "60", "First activation must display 60.");
            chrome.UpdateLayout();
            var center = flyout.TranslatePoint(new Point(flyout.ActualWidth / 2, 0), chrome);
            var anchor = speaker.TranslatePoint(new Point(speaker.ActualWidth / 2, 0), chrome);
            Require(Math.Abs(center.X - anchor.X) < 1 && flyout.ActualWidth > speaker.ActualWidth &&
                flyout.ActualWidth < speaker.ActualWidth * 1.3, "The flyout is not narrowly centered.");
            var hit = chrome.InputHitTest(slider.TranslatePoint(new Point(slider.ActualWidth / 2, 25), chrome));
            Require(hit == slider || hit is Visual && slider.IsAncestorOf((Visual)hit), "The track cannot receive a hit.");
            var contents = (StackPanel)flyout.Child;
            Require(contents.Children.Count == 2 && contents.Children[0] == label && contents.Children[1] == slider,
                "The flyout contains an extra control.");

            CheckAudio(player, mode, false, result);
            SaveLayer(chrome, Path.Combine(output, "gain-60.png"));
            Click(speaker);
            Require(flyout.IsVisible && slider.Value == 60 && label.Text == "60", "Mute changed the flyout or gain.");
            CheckAudio(player, mode, true, result);
            SaveLayer(chrome, Path.Combine(output, "muted-60.png"));
            Click(speaker);
            Require(flyout.IsVisible && slider.Value == 60, "Restore changed the flyout or gain.");
            CheckAudio(player, mode, false, result);

            var track = (Track)slider.Template.FindName("PART_Track", slider);
            var sample = Method(player, "SetVolumeFromTrack");
            double travel = track.ActualHeight - track.Thumb.ActualHeight;
            Require(travel >= 60, "The usable vertical track is too short.");
            var samples = new[] { 23, 35, 50, 68, 82 };
            foreach (int level in samples)
            {
                double y = track.Thumb.ActualHeight / 2 + travel * (1 - level / 100d);
                sample.Invoke(player, new object[] { track, y });
                Require(slider.Value == level && label.Text == level.ToString(CultureInfo.InvariantCulture),
                    "The track position did not apply the expected gain.");
            }
            sample.Invoke(player, new object[] { track, track.ActualHeight + 5 });
            Require(slider.Value == 0, "Track movement should clamp at zero.");
            sample.Invoke(player, new object[] { track, -5d });
            Require(slider.Value == 100, "Track movement should clamp at 100.");
            Slider.DecreaseSmall.Execute(null, slider);
            Require(slider.Value == 95, "The slider keyboard command did not step down by five.");

            RightPress(track);
            Require(flyout.IsVisible, "A routed press inside the flyout closed it.");
            RightPress(chrome);
            Require(!flyout.IsVisible, "A routed press outside the flyout did not close it.");
            Click(speaker);
            Require(flyout.IsVisible && !(bool)Field(player, "muted"), "First activation after dismissal muted the player.");
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(chrome), 0, Key.Escape)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            };
            slider.RaiseEvent(escape);
            Require(escape.Handled && !flyout.IsVisible, "Routed Escape did not close the flyout.");
            result.WriteLine("PASS {0}. Widths {1:0.0}/{2:0.0} DIP (speaker/flyout); track {3:0.0} DIP; samples {4}; inside, outside and Escape routed successfully.",
                mode, speaker.ActualWidth, flyout.Width, travel, string.Join(",", samples));
        }
        finally
        {
            window.Close();
            app.Shutdown();
        }
    }

    private static void CheckAudio(object player, string mode, bool muted, TextWriter result)
    {
        if (mode == "VLC")
        {
            var native = Field(player, "player");
            Wait(() => (int)Property(native, "Volume") == 60 && (bool)Property(native, "Mute") == muted, "VLC audio state", 4);
            result.WriteLine("VLC backend volume={0} muted={1}", Property(native, "Volume"), Property(native, "Mute"));
            return;
        }
        var browser = Field(player, "web");
        var core = Field(browser, "core");
        Wait(() =>
        {
            var work = (Task<string>)core.GetType().GetMethod("ExecuteScriptAsync").Invoke(core, new object[] {
                "(() => { const v = document.querySelector('video'); return v ? [v.volume, v.muted, v.paused, v.videoWidth] : null; })()"
            });
            Wait(() => work.IsCompleted, "WebView audio sample", 3);
            var fields = work.Result.Trim('[', ']').Split(',');
            result.WriteLine("Bilibili backend viewMute={0} media={1}", Property(core, "IsMuted"), work.Result);
            return (bool)Property(core, "IsMuted") == muted && fields.Length == 4 &&
                fields[0].Trim() == "0.6" && fields[1].Trim() == (muted ? "true" : "false") &&
                fields[2].Trim() == "true" && int.Parse(fields[3], CultureInfo.InvariantCulture) > 0;
        }, "WebView gain and mute", 5);
    }

    private static void SaveLayer(Grid chrome, string path)
    {
        var size = new Rect(0, 0, chrome.ActualWidth, chrome.ActualHeight);
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(Brushes.Black, null, size);
            draw.DrawRectangle(new VisualBrush(chrome), null, size);
        }
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(path))
            png.Save(file);
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static void RightPress(UIElement element)
    {
        element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent
        });
    }

    private static object Field(object target, string name) { return target.GetType().GetField(name, Fields).GetValue(target); }
    private static object Property(object target, string name) { return target.GetType().GetProperty(name).GetValue(target, null); }
    private static MethodInfo Method(object target, string name) { return target.GetType().GetMethod(name, Fields); }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private static void Wait(Func<bool> condition, string description, double seconds)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed.TotalSeconds >= seconds)
                throw new TimeoutException(description);
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(40);
        }
    }
}
