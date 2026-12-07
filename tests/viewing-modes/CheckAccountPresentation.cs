using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static class CheckAccountPresentation
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    [STAThread]
    private static int Main(string[] args)
    {
        try { Check(args); return 0; }
        catch (Exception error)
        {
            for (; error != null; error = error.InnerException)
                Console.Error.WriteLine(error.GetType().FullName + ": " + error.Message + "\n" + error.StackTrace);
            return 1;
        }
    }

    private static void Check(string[] args)
    {
        var desktop = new StringBuilder(160);
        int bytes;
        Expect(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, desktop,
            desktop.Capacity * sizeof(char), out bytes) &&
            desktop.ToString().StartsWith("TwinPlayPreview28-", StringComparison.Ordinal),
            "the render probe requires the private TwinPlay desktop");
        var app = Assembly.LoadFrom(Path.GetFullPath(args[0]));
        var output = Directory.CreateDirectory(args[1]).FullName;
        foreach (var name in new[] { "PLAYLIST_DATA", "SHORT_DATA", "CHAT_DATA", "LOG_DIR", "WEBVIEW_DATA", "DOUYIN_WEBVIEW_DATA" })
            Environment.SetEnvironmentVariable("TWINPLAY_" + name, Path.Combine(output, name));

        using (var xaml = app.GetManifestResourceStream("TwinPlay.MainWindow.xaml"))
        {
            var window = (Window)XamlReader.Load(xaml);
            var controllerType = app.GetType("TwinPlay.WindowController", true);
            var controller = Activator.CreateInstance(controllerType, Instance, null, new object[] { window }, null);
            var bili = controllerType.GetField("bilibiliAccount", Instance).GetValue(controller);
            var douyin = controllerType.GetField("douyinAccount", Instance).GetValue(controller);
            var update = controllerType.GetMethod("UpdatePlatformAccounts", Instance);
            var accountType = app.GetType("TwinPlay.PlatformAccountStatus", true);
            var button = (Button)window.FindName("ShowAccounts");
            var mark = (Canvas)window.FindName("AccountsReadyMark");
            var chrome = (Grid)window.FindName("MovieChrome");
            var player = controllerType.GetField("player", Instance).GetValue(controller);
            var overlay = player.GetType().GetField("overlay", Instance).GetValue(player);
            var layerWindow = (Window)overlay.GetType().GetProperty("Window").GetValue(overlay, null);
            layerWindow.Content = null;
            var stage = new Window
            {
                Width = 960, Height = 640, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                Background = Brushes.Black, ShowInTaskbar = false, ShowActivated = false, Resources = window.Resources,
                Content = chrome
            };
            stage.Show();
            var panel = (StackPanel)controllerType.GetField("accountsPanel", Instance).GetValue(controller);
            player.GetType().GetMethod("ToggleViewingFlyout", Instance).Invoke(player, new object[] { panel, button });

            for (int bits = 0; bits < 4; bits++)
            {
                bool biliIn = (bits & 1) != 0;
                bool douyinIn = (bits & 2) != 0;
                Supply(accountType, bili, biliIn, "模拟 B 站账号", "123456");
                Supply(accountType, douyin, douyinIn, "模拟抖音账号", "654321");
                update.Invoke(controller, null);
                Expect(mark.Visibility == (bits == 3 ? Visibility.Visible : Visibility.Collapsed), "combined mark");
                Expect(AutomationProperties.GetName(button) == (bits == 3 ? "账号管理，两个平台均已登录" : "账号管理"),
                    "accessible combined state");
                CheckRow(window, "Bilibili", biliIn, "123456");
                CheckRow(window, "Douyin", douyinIn, "654321");

                chrome.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
                chrome.Measure(new Size(960, 640));
                chrome.Arrange(new Rect(0, 0, 960, 640));
                chrome.UpdateLayout();
                var bitmap = new RenderTargetBitmap(960, 640, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(chrome);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(Path.Combine(output, "simulated-account-" + bits + ".png")))
                    encoder.Save(stream);
                Console.WriteLine("PASS simulated state " + bits + " Bilibili=" + biliIn + " Douyin=" + douyinIn);
            }
            Supply(accountType, douyin, false, null, null);
            update.Invoke(controller, null);
            Expect(mark.Visibility == Visibility.Collapsed, "combined mark is removed at sign out");
            Expect(((TextBlock)Find(window, "DouyinAccountStatus")).Text == "已退出或登录过期", "ended login state");
            Supply(accountType, douyin, true, "模拟重新登录", "999999");
            update.Invoke(controller, null);
            CheckRow(window, "Douyin", true, "999999");
            Expect(mark.Visibility == Visibility.Visible, "combined mark returns after sign in");
            Console.WriteLine("PASS simulated sign-out/expiry and new identity");
            ((Button)Find(window, "CloseAccounts")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CheckWheelRoute(app, player, chrome);
            stage.Close();
        }
    }

    private static void CheckWheelRoute(Assembly app, object player, Grid chrome)
    {
        var mode = Enum.Parse(app.GetType("TwinPlay.RoomMode", true), "ShortVideo");
        var viewing = Activator.CreateInstance(app.GetType("TwinPlay.RoomViewingState", true),
            new object[] { mode, false, null, 0L, false, null });
        var playback = Activator.CreateInstance(app.GetType("TwinPlay.PlaybackState", true),
            new object[] { 0L, false, 0d, 0d, 1, 0L, 0L, false, 1, 1d, 0, 0, 0, viewing });
        var type = player.GetType();
        type.GetField("state", Instance).SetValue(player, playback);
        var canControl = type.GetField("canControl", Instance);
        int swipes = 0;
        type.GetEvent("ShortSwipe", Instance).AddEventHandler(player, (Action)(() => swipes++));
        canControl.SetValue(player, false);
        Wheel(chrome, -120);
        Expect(swipes == 0, "the follower cannot advance from the video surface");
        canControl.SetValue(player, true);
        Wheel(chrome, 120);
        Expect(swipes == 0, "scroll-up leaves the current short work alone");
        Wheel(chrome, -120);
        Expect(swipes == 1, "scroll-down invokes the same short advance route as a swipe");
        var isSwipe = type.GetMethod("IsUpwardSwipe", BindingFlags.Static | BindingFlags.NonPublic);
        Expect((bool)isSwipe.Invoke(null, new object[] { new Point(300, 300), new Point(304, 221) }),
            "vertical upward swipe is accepted");
        Expect(!(bool)isSwipe.Invoke(null, new object[] { new Point(300, 300), new Point(380, 230) }),
            "predominantly horizontal drag is ignored");
        Console.WriteLine("PASS simulated WPF routed wheel, follower permission, and upward gesture");
    }

    private static void Wheel(Grid chrome, int delta)
    {
        chrome.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
        {
            RoutedEvent = Mouse.PreviewMouseWheelEvent
        });
    }

    private static void Supply(Type type, object platform, bool signedIn, string nickname, string uid)
    {
        var account = Activator.CreateInstance(type);
        type.GetProperty("Outcome").SetValue(account, signedIn ? "signed-in" : "signed-out", null);
        type.GetProperty("Nickname").SetValue(account, signedIn ? nickname : null, null);
        type.GetProperty("Uid").SetValue(account, signedIn ? uid : null, null);
        platform.GetType().GetProperty("Status").SetValue(platform, account, null);
    }

    private static FrameworkElement Find(Window window, string id)
    {
        var chrome = (Grid)window.FindName("MovieChrome");
        return Find(chrome, id);
    }

    private static FrameworkElement Find(DependencyObject visual, string id)
    {
        var element = visual as FrameworkElement;
        if (element != null && AutomationProperties.GetAutomationId(element) == id)
            return element;
        foreach (object child in LogicalTreeHelper.GetChildren(visual))
        {
            var current = child as DependencyObject;
            if (current != null)
            {
                var found = Find(current, id);
                if (found != null)
                    return found;
            }
        }
        return null;
    }

    private static void CheckRow(Window window, string id, bool signedIn, string uid)
    {
        var status = (TextBlock)Find(window, id + "AccountStatus");
        var identity = (TextBlock)Find(window, id + "AccountIdentity");
        Expect((status.Text == "已登录") == signedIn, id + " sign-in status");
        Expect(identity.Visibility == (signedIn ? Visibility.Visible : Visibility.Collapsed), id + " identity visibility");
        if (signedIn)
            Expect(identity.Text.Contains("UID " + uid), id + " UID remains in panel");
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint threadId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder text, int size, out int needed);

    private static void Expect(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
