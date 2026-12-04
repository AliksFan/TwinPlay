using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

internal static class ChatWpfProbe
{
    [STAThread]
    private static int Main(string[] args)
    {
        using (var log = new StreamWriter(Path.Combine(args[1], "wpf.txt"), false))
        {
            try
            {
                Run(Assembly.LoadFrom(args[0]), args[1], log);
                return 0;
            }
            catch (Exception error)
            {
                log.WriteLine(error);
                return 1;
            }
        }
    }

    private static void Run(Assembly app, string output, TextWriter log)
    {
        Environment.SetEnvironmentVariable("TWINPLAY_CHAT_DATA", output);
        var chrome = new Grid { Focusable = true, Background = System.Windows.Media.Brushes.Black };
        var style = new Style(typeof(Button));
        var window = new Window { Width = 800, Height = 560, Content = chrome, ShowInTaskbar = false, ShowActivated = false };
        var type = app.GetType("TwinPlay.RoomChatOverlay", true);
        var entryType = app.GetType("TwinPlay.RoomChatEntry", true);
        var overlay = Activator.CreateInstance(type, chrome, window, style, null);
        var profile = Field(overlay, "Preferences");
        var rows = (StackPanel)Field(overlay, "rows");
        var input = (TextBox)Field(overlay, "input");
        var surface = (Canvas)Field(overlay, "surface");
        var group = (StackPanel)Field(overlay, "group");
        var self = Guid.NewGuid();
        var ready = Enum.Parse(app.GetType("TwinPlay.ChatAccess", true), "Ready");
        int sent = 0;
        string body = null;
        Guid token = Guid.Empty;
        Call(overlay, "Bind", self, (Func<Guid, string, bool>)((key, text) =>
        {
            sent++;
            token = key;
            body = text;
            return true;
        }), ready);

        window.Show();
        Pump(100);
        Require((int)Field(profile, "FontSize") == 16 && (int)Field(profile, "Lifetime") == 8 &&
            (int)Field(profile, "Limit") == 4 && !(bool)Field(profile, "Right"), "default chat settings");
        Require(rows.Children.Count == 0, "empty room");
        Require(KeyAt(overlay, chrome, Key.Enter, true) && input.IsVisible, "Enter opens the composer");
        var choices = (WrapPanel)Field(overlay, "faceChoices");
        window.Width = 260;
        window.Height = 280;
        Pump(100);
        Call(overlay, "ToggleFaces");
        Pump(100);
        var scroll = (ScrollViewer)choices.Parent;
        Require(scroll.ScrollableHeight > 0, "the picker scrolls in a deliberately constrained host");
        var lastChoice = (Button)choices.Children[13];
        lastChoice.BringIntoView();
        Pump(100);
        var lastCenter = lastChoice.TranslatePoint(new Point(lastChoice.ActualWidth / 2, lastChoice.ActualHeight / 2), surface);
        var hit = surface.InputHitTest(lastCenter) as DependencyObject;
        Require(scroll.VerticalOffset > 0 && (hit == lastChoice || lastChoice.IsAncestorOf(hit)),
            "the final kaomoji becomes clickable after scrolling");
        log.WriteLine("PASS The combined picker scrolls and its last item becomes clickable in a constrained WPF host.");
        Call(overlay, "ToggleFaces");
        window.Width = 800;
        window.Height = 560;
        Pump(100);
        input.Text = "中 文";
        Require(KeyAt(overlay, chrome, Key.Escape, true) && !input.IsVisible, "Escape closes the composer");
        Require(KeyAt(overlay, chrome, Key.Enter, true) && input.Text == "中 文", "reopened draft");
        input.Select(1, 0);
        Call(overlay, "ToggleFaces");
        Require(choices.Children.Count == 14, "one panel has both kinds of choices");
        Click((Button)choices.Children[2]);
        Require(input.Text == "中❤️ 文" && input.CaretIndex == 3, "inserted emoji at caret");
        Call(overlay, "ToggleFaces");
        Click((Button)choices.Children[8]);
        Require(input.Text == "中❤️(・ω・)ノ 文", "inserted kaomoji at caret");
        var expected = input.Text + " 👩🏽‍🚀";
        input.Text = expected;
        SetField(overlay, "imeComposing", true);
        Call(overlay, "Submit");
        Require(sent == 0, "composition guard blocks sending");
        SetField(overlay, "imeComposing", false);
        Click((Button)Field(overlay, "send"));
        Call(overlay, "Submit");
        Require(sent == 1 && token != Guid.Empty && body == expected, "single submission with combined emoji");
        AddEntry(overlay, entryType, 1, self, token, body);
        Require(!input.IsVisible && input.Text.Length == 0, "acknowledgement clears and closes the composer");
        log.WriteLine("PASS Enter opens, Escape retains draft, emoji and kaomoji insert at caret, composition guard blocks submission, one send is acknowledged. WPF-level input only.");

        window.UpdateLayout();
        var row = (Border)rows.Children[0];
        var down = row.TranslatePoint(new Point(20, 8), chrome);
        ChatWpfPointer.Drag(chrome, row, surface, down, new Point(chrome.ActualWidth + 20, down.Y));
        var right = row.TranslatePoint(new Point(row.ActualWidth, 0), chrome).X;
        Require(Math.Abs(right - chrome.ActualWidth) <= 1, "short row reaches chrome right");
        Require(!(bool)Field(profile, "Right"), "drag preserves left alignment");
        log.WriteLine("PASS Routed down / move / up acquire and release mouse capture and move the short row to the right edge.");

        var clock = Stopwatch.StartNew();
        Pump(1050);
        for (int sequence = 2; sequence <= 5; sequence++)
            AddEntry(overlay, entryType, sequence, Guid.NewGuid(), Guid.NewGuid(), "测试 " + sequence);
        Require(FirstRow(rows) == "ChatRow2" && rows.Children.Count == 4, "fifth entry evicts first");
        Pump(1050);
        AddEntry(overlay, entryType, 6, Guid.NewGuid(), Guid.NewGuid(), "独立计时");
        Require(FirstRow(rows) == "ChatRow3" && rows.Children.Count == 4, "latest four remain");
        Pump((int)Math.Max(0, 9500 - clock.ElapsedMilliseconds));
        Require(FirstRow(rows) == "ChatRow6" && rows.Children.Count == 1, "earlier live rows expire independently");
        Pump((int)Math.Max(0, 10450 - clock.ElapsedMilliseconds));
        Require(rows.Children.Count == 0, "expiration without any playback input");
        log.WriteLine("PASS Defaults 16/8 s/4/left. Fifth entry evicts first; independently timed rows expire while no playback events run.");

        SetField(profile, "X", .67);
        SetField(profile, "Y", .31);
        SetField(profile, "Right", true);
        Call(overlay, "UpdatePreferences");
        Call(overlay, "SetPreview", true);
        Pump(100);
        CheckRelative(surface, group);
        window.Width = 1280;
        window.Height = 810;
        Pump(100);
        CheckRelative(surface, group);
        var reloaded = Activator.CreateInstance(profile.GetType());
        Require((bool)Field(reloaded, "Right") && (double)Field(reloaded, "X") == .67 &&
            (double)Field(reloaded, "Y") == .31, "persisted normalized placement");
        log.WriteLine("PASS Normalized position stays inside the safe area at two window sizes and reloads with alignment.");
        window.Close();

        var legacyDirectory = Path.Combine(output, "legacy");
        Directory.CreateDirectory(legacyDirectory);
        File.WriteAllLines(Path.Combine(legacyDirectory, "chat-display.txt"), new[] { "14", "12", "6", "right", "0.22", "0.39" });
        Environment.SetEnvironmentVariable("TWINPLAY_CHAT_DATA", legacyDirectory);
        var legacy = Activator.CreateInstance(profile.GetType());
        Require((int)Field(legacy, "FontSize") == 14 && (int)Field(legacy, "Lifetime") == 12 &&
            (int)Field(legacy, "Limit") == 6 && (bool)Field(legacy, "Right") && (double)Field(legacy, "X") == .22 &&
            (double)Field(legacy, "Y") == .39, "existing six-line display profile loads unchanged");
        Environment.SetEnvironmentVariable("TWINPLAY_CHAT_DATA", output);
        log.WriteLine("PASS Legacy display profile preserves all six values.");

        var outbox = Activator.CreateInstance(app.GetType("TwinPlay.RoomOutbox", true));
        var history = Activator.CreateInstance(app.GetType("TwinPlay.RoomChatHistory", true));
        Call(history, "Append", new byte[] { 1 });
        Call(history, "Append", new byte[] { 2 });
        Call(outbox, "StartChat", history, 0);
        Require(((byte[])Call(outbox, "Take"))[0] == 1, "first replay packet");
        Call(outbox, "QueueControl", new byte[] { 9 });
        Require(((byte[])Call(outbox, "Take"))[0] == 9, "control beats remaining replay packets");
        Call(history, "Append", new byte[] { 3 });
        Require(((byte[])Call(outbox, "Take"))[0] == 2 && ((byte[])Call(outbox, "Take"))[0] == 3, "replay and live preserve order");
        Require((bool)Call(outbox, "QueueChatRequest", new byte[] { 8 }), "chat request queues");
        Call(outbox, "QueueControl", new byte[] { 10 });
        Require(((byte[])Call(outbox, "Take"))[0] == 10 && ((byte[])Call(outbox, "Take"))[0] == 8,
            "guest control beats queued chat");
        Call(outbox, "Complete");
        log.WriteLine("PASS Host playback control preempts replay, guest control preempts chat submission, and live traffic follows remaining replay in order.");
    }

    private static void CheckRelative(Canvas surface, StackPanel group)
    {
        Require(Math.Abs(Canvas.GetLeft(group) - .67 * (surface.ActualWidth - group.ActualWidth)) < 1,
            "relative horizontal position");
        Require(Math.Abs(Canvas.GetTop(group) - .31 * (surface.ActualHeight - group.ActualHeight)) < 1,
            "relative vertical position");
    }

    private static void AddEntry(object overlay, Type type, int seq, Guid sender, Guid token, string text)
    {
        var entries = Array.CreateInstance(type, 1);
        entries.SetValue(Activator.CreateInstance(type, seq, DateTimeOffset.UtcNow, sender, token, "测试", text), 0);
        Call(overlay, "Receive", entries);
    }

    private static string FirstRow(Panel rows)
    {
        var row = (Border)rows.Children[0];
        return AutomationProperties.GetAutomationId(((Grid)row.Child).Children[1]);
    }

    private static bool KeyAt(object overlay, System.Windows.Media.Visual source, Key key, bool playerIsFocused)
    {
        return (bool)Call(overlay, "HandleKey",
            new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source), Environment.TickCount, key),
            playerIsFocused);
    }

    private static void Click(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button)); }

    private static object Field(object target, string name)
    {
        return target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).GetValue(target);
    }

    private static void SetField(object target, string name, object value)
    {
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).SetValue(target, value);
    }

    private static object Call(object target, string name, params object[] args)
    {
        return target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Invoke(target, args);
    }

    private static void Pump(int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
    }

    private static void Require(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException(description);
    }
}
