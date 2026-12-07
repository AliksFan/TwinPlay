using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Expression = System.Linq.Expressions.Expression;

internal sealed partial class ShortcutWpfProbe
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly Assembly app;
    private readonly Window window;
    private readonly Grid chrome;
    private readonly object player;
    private readonly Button[,] slots;
    private readonly List<string> roomActions = new List<string>();
    private int swipes, submitted;
    private long cinemaEntry;

    [STAThread]
    private static int Main(string[] args)
    {
        using (var log = new StreamWriter(Path.Combine(args[1], args[2] + ".txt")))
        {
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                foreach (var data in new[] { "SHORTCUT_DATA", "CHAT_DATA", "SHORT_DATA", "PLAYLIST_DATA", "WEBVIEW_DATA", "DOUYIN_WEBVIEW_DATA", "LOG_DIR" })
                    Environment.SetEnvironmentVariable("TWINPLAY_" + data, Path.Combine(args[1], data));
                var probe = new ShortcutWpfProbe(Assembly.LoadFrom(args[0]));
                try
                {
                    if (args[2] == "public-media") probe.PublicMedia(args[1], log);
                    else if (args[2] == "handoff") probe.ProbeShortHandoff(log);
                    else if (args[2] == "handoff-public") probe.ProbePublicHandoff(args[1], log);
                    else if (args[2] == "edit") probe.Edit(args[1], log);
                    else probe.Restart(log);
                }
                finally { probe.window.Close(); }
                return 0;
            }
            catch (Exception error) { log.WriteLine(error); return 1; }
            finally { application.Shutdown(); }
        }
    }

    private ShortcutWpfProbe(Assembly assembly)
    {
        app = assembly;
        using (var xaml = app.GetManifestResourceStream("TwinPlay.MainWindow.xaml"))
            window = (Window)XamlReader.Load(xaml);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        var action = Expression.Parameter(Type("PlaybackAction"));
        var value = Expression.Parameter(typeof(double));
        var episode = Expression.Parameter(typeof(long));
        var callback = Expression.Call(Expression.Constant(this), GetType().GetMethod("Request", Members),
            Expression.Convert(action, typeof(object)), value, episode);
        player = Activator.CreateInstance(Type("RoomPlayer"), window, Expression.Lambda(callback, action, value, episode).Compile(),
            (Action<long>)delegate { }, (Action<long>)(entry => cinemaEntry = entry));
        slots = (Button[,])Field(player, "shortcutSlots");
        chrome = Find<Grid>("MovieChrome");
        player.GetType().GetEvent("ShortSwipe").AddEventHandler(player, (Action)(() => swipes++));
        var chat = Property(player, "Chat");
        Call(chat, "Bind", Guid.NewGuid(), (Func<Guid, string, bool>)delegate { submitted++; return true; }, Enum.Parse(Type("ChatAccess"), "Ready"));
        window.Show();
        Call(Field(player, "overlay"), "SetEnabled", true);
        Pump();
        Require(chrome.IsVisible, "Owned playback layer is visible on the inactive test desktop.");
    }

    private void Edit(string output, TextWriter log)
    {
        Mode("ShortVideo");
        var next = Find<Button>("ShortNext");
        Require((string)next.ToolTip == "上划或向下滚动看下一条 · ↓ / PageDown", "Default keys in hint.");
        Require(Press(chrome, Key.Down) && Press(chrome, Key.PageDown) && !Press(chrome, Key.Up) && swipes == 2,
            "Both default keys call the next-work action once and Up is free.");
        var defaultChatInput = (TextBox)Field(Property(player, "Chat"), "input");
        Require(Press(chrome, Key.Enter) && defaultChatInput.IsVisible, "Enter opens chat with the default configuration.");
        Require(Press(defaultChatInput, Key.Escape), "Esc closes the default chat composer.");

        var surface = Find<Grid>("VideoSurface");
        var settings = Find<Border>("MorePanel");
        Rect original = Bounds(surface);
        OpenEditor();
        Require(Find<TextBlock>("SettingsTitle").Text == "快捷键" && slots.Length == 24, "Title and all 12 two-slot rows.");
        double rightEdge = chrome.PointToScreen(new Point(chrome.ActualWidth - 24, 0)).X;
        Require(Bounds(surface) == original && Math.Abs(Bounds(settings).Right - rightEdge) <= 1,
            "Settings opens at the right edge and all four video-surface edges remain fixed.");
        SaveLayer(Path.Combine(output, "shortcut-page.png"));
        var first = Slot("ShortNext", 0);
        var second = Slot("ShortNext", 1);
        var status = Find<TextBlock>("ShortcutStatus");
        Click(first);
        Require(Press(first, Key.PageDown) && status.Text.Contains("短视频下一条") && Equals(first.Content, "请按键"),
            "Duplicate key in the same action is rejected with its action name.");
        Require(Press(first, Key.Space) && status.Text.Contains("播放 / 暂停"), "Duplicate key in another action is rejected.");
        Require(Press(first, Key.Escape) && Find<TextBlock>("SettingsTitle").Text == "快捷键" && Equals(first.Content, "↓"),
            "First Escape cancels capture and keeps the editor open.");
        Click(first);
        Require(!Press(first, Key.Tab) && Equals(first.Content, "↓"), "Tab cancels capture and remains available to WPF.");
        Bind("ShortNext", 0, Key.S, "S");
        Require((string)next.ToolTip == "上划或向下滚动看下一条 · S / PageDown", "Both bindings are reflected in the button hint.");
        Bind("ShortNext", 1, Key.Delete, "未绑定");
        Bind("NextEpisode", 0, Key.N, "N");
        Bind("PreviousEpisode", 0, Key.B, "B");
        Bind("Mute", 0, Key.M, "M");
        Bind("VolumeUp", 0, Key.Add, "Add");
        Bind("VolumeDown", 0, Key.Subtract, "Subtract");
        Bind("Chat", 0, Key.C, "C");
        Bind("SkipIntro", 1, Key.I, "I");
        CloseEditor();
        Require(Bounds(surface) == original && (string)next.ToolTip == "上划或向下滚动看下一条 · S", "Closing preserves all four edges and the edited hint.");
        log.WriteLine("PASS editor title, 24 slots, right-edge overlay, four unchanged viewport edges, duplicate rejection, Esc, Tab, S rebind, clear and tooltips.");

        var play = Find<Button>("TogglePlay");
        Click(play);
        Require(Press(play, Key.S) && swipes == 3 && !Press(play, Key.Down) && !Press(play, Key.PageDown),
            "After a playback button click, only the configured next-work key fires.");
        var interaction = Find<Button>("ShortLike");
        Require(Press(interaction, Key.S) && swipes == 4, "Playback shortcut uses the interaction button's routed focus target.");
        Require(!Press(chrome, Key.N) && !Press(chrome, Key.B), "Episode shortcuts are inactive in the short room.");
        Require(Press(play, Key.Space) && roomActions.Count(action => action == "Play:0:8") == 2, "Button action and playback key share the room action.");
        Require(Press(chrome, Key.Left) && Press(chrome, Key.Right) && Press(chrome, Key.I) &&
            roomActions.Contains("SeekRelative:-5:8") && roomActions.Contains("SeekRelative:5:8") && roomActions.Contains("SkipIntro:0:8"), "Seek and skip use the room actions.");
        Access(false);
        Require(!Press(chrome, Key.S) && swipes == 4, "Follower cannot request the next short work.");
        var count = roomActions.Count;
        Press(chrome, Key.Space);
        Press(chrome, Key.I);
        Require(roomActions.Count == count, "Follower cannot send play or skip actions.");
        Access(true);
        Require(Press(chrome, Key.M) && (bool)Field(player, "muted"), "Local mute works on the Douyin player path.");
        var volume = Find<Slider>("AudioVolume");
        Require(Press(chrome, Key.Subtract) && volume.Value == 95 && Press(chrome, Key.Add) && volume.Value == 100, "Local volume keys use the volume step.");
        Click(Find<Button>("AudioOptions"));
        Call(player, "UpdateControls");
        Require(Find<Border>("VolumeFlyout").IsVisible && !Press(volume, Key.Add) && Press(volume, Key.Escape),
            "The Douyin volume panel persists through refresh and its slider retains keyboard input.");
        Require(Press(chrome, Key.F) && (bool)Property(Field(player, "windowChrome"), "Fullscreen") && Press(chrome, Key.Escape) &&
            !(bool)Property(Field(player, "windowChrome"), "Fullscreen"), "Fullscreen enters with F and leaves with Esc.");
        Pump();
        Require(!Press(chrome, Key.Enter) && Press(chrome, Key.C), "Chat opens only from the configured key.");
        var chat = Property(player, "Chat");
        var input = (TextBox)Field(chat, "input");
        Require(input.IsVisible && InputMethod.GetIsInputMethodEnabled(input), "Chat editor and its input method are enabled.");
        input.Text = "中文 S";
        SetField(chat, "imeComposing", true);
        Require(!Press(input, Key.S) && !Press(input, Key.Space) && !Press(input, Key.ImeProcessed) &&
            !Press(input, Key.Escape) && input.IsVisible && submitted == 0 && swipes == 4, "Draft and composition keep their keys.");
        SetField(chat, "imeComposing", false);
        Require(Press(input, Key.Escape) && !input.IsVisible && input.Text == "中文 S", "Non-composing Escape closes the chat and keeps the draft.");
        Click(Find<Button>("ShowMore"));
        Click(Find<Button>("PlaybackRate"));
        var options = Find<StackPanel>("SettingsOptions");
        Require(options.IsVisible && !Press((UIElement)options.Children[0], Key.S) && !Press((UIElement)options.Children[0], Key.Down),
            "Settings option buttons keep list navigation and never run playback actions.");
        Require(Press((UIElement)options.Children[0], Key.Escape), "Esc returns from the options page.");
        Click(Find<Button>("CloseMore"));
        log.WriteLine("PASS playback button and interaction target, shared actions, short and follower scope, Douyin local audio/fullscreen controls, remapped chat, composition guard and options navigation.");

        Mode("Free");
        Require(!Press(chrome, Key.S) && Press(chrome, Key.N) && Press(chrome, Key.B) &&
            roomActions.Contains("NextEpisode:3:8") && roomActions.Contains("PreviousEpisode:1:8"), "Free mode episode actions and no short advance.");
        Mode("Cinema");
        Require(!Press(chrome, Key.S) && Press(chrome, Key.N) && cinemaEntry == 103 && Press(chrome, Key.B) && cinemaEntry == 101,
            "Cinema selects the existing queue IDs and does not advance short work.");
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        Pump();
        OpenEditor();
        var last = Slot("Chat", 1);
        last.BringIntoView();
        Pump();
        var hit = chrome.InputHitTest(last.TranslatePoint(new Point(last.ActualWidth / 2, last.ActualHeight / 2), chrome)) as DependencyObject;
        Require(hit == last || last.IsAncestorOf(hit), "The last slot is fully reachable at the minimum window size.");
        SaveLayer(Path.Combine(output, "shortcut-page-minimum.png"));
        CloseEditor();
        OpenEditor();
        Require(Equals(Slot("ShortNext", 0).Content, "S") && Equals(Slot("ShortNext", 1).Content, "未绑定"), "Close and reopen keeps edited keys.");
        log.WriteLine("PASS Free and Cinema action scope, minimum-size scroll reach, and closing/reopening the editor.");
    }

    private void Restart(TextWriter log)
    {
        Mode("ShortVideo");
        OpenEditor();
        Require(Equals(Slot("ShortNext", 0).Content, "S") && Equals(Slot("ShortNext", 1).Content, "未绑定"), "S and clear survived a new process.");
        Require(Equals(Slot("SkipIntro", 0).Content, "O") && Equals(Slot("SkipIntro", 1).Content, "I"), "Two assigned slots survived a new process.");
        CloseEditor();
        Require(Press(chrome, Key.S) && !Press(chrome, Key.Down) && !Press(chrome, Key.PageDown) && swipes == 1, "Restart dispatches only the bound key.");
        Call(player, "OnWebShortcut", KeyInterop.VirtualKeyFromKey(Key.S));
        Call(player, "OnWebShortcut", KeyInterop.VirtualKeyFromKey(Key.Down));
        Require(swipes == 2, "The WebView bridge entry uses the same saved binding as WPF.");
        log.WriteLine("PASS fresh process reloaded saved, empty and dual slots and dispatched the same S binding via WPF and the browser bridge entry.");
    }

    private void PublicMedia(string output, TextWriter log)
    {
        Find<Button>("ShortNext").Visibility = Visibility.Visible;
        Call(player, "SetRoomAccess", true, true);
        Call(player, "ShowCinema");
        var workType = Type("ShortWork");
        var bili = workType.GetMethod("Bilibili").Invoke(null, new object[] { "BV1Kb411W75N", 2 });
        var biliSource = Activator.CreateInstance(Type("EpisodeSource"), "BV1Kb411W75N", 2, 84319446L, "Public Bilibili", null);
        OpenWork(bili, biliSource, 11, "Bilibili opens and decodes its public P2");
        var core = Field(Field(player, "web"), "core");
        CheckPublicFit(core, "#bilibili-player video", "cover", "bilibili-landscape", output, log);
        DevTools(core, "Emulation.setFocusEmulationEnabled", "{\"enabled\":true}");
        BrowserKey(core, "s", "KeyS", 83, "s");
        Wait(() => swipes == 1, "Bilibili's trusted key event reached the remapped short action", 5);
        BrowserKey(core, "ArrowDown", "ArrowDown", 40);
        BrowserKey(core, "PageDown", "PageDown", 34);
        Require(swipes == 1, "Old bindings on the real Bilibili surface cannot request the next work.");
        const string installField = @"(() => {
            const field = document.createElement('input'); field.id = 'tp-shortcut-probe';
            field.style.cssText = 'position:fixed;top:0;left:0;z-index:2147483647;visibility:visible!important';
            document.body.append(field); field.focus(); return document.activeElement === field;
        })()";
        Require(Evaluate(core, installField) == "true", "Temporary isolated Bilibili document input receives focus.");
        BrowserKey(core, "s", "KeyS", 83, "s");
        Require(Evaluate(core, "document.activeElement.value") == "\"s\"" && swipes == 1,
            "Actual browser key types into the focused input without invoking the shortcut.");
        DevTools(core, "Input.imeSetComposition", "{\"text\":\"中文\",\"selectionStart\":2,\"selectionEnd\":2}");
        Require(Evaluate(core, "document.activeElement.value").Contains("中文") && swipes == 1, "Browser IME composes without advancing.");
        DevTools(core, "Input.imeSetComposition", "{\"text\":\"\",\"selectionStart\":0,\"selectionEnd\":0}");
        Require(Evaluate(core, @"(() => { const field = document.activeElement; field.remove();
            const list = document.createElement('div'); list.setAttribute('role','listbox'); list.tabIndex = 0;
            list.style.visibility = 'visible'; document.body.append(list); list.focus();
            list.addEventListener('keydown', e => {list.dataset.key = e.key}); return list === document.activeElement; })()") == "true",
            "Temporary isolated Bilibili list receives focus.");
        BrowserKey(core, "s", "KeyS", 83, "s");
        Require(Evaluate(core, "document.activeElement.dataset.key") == "\"s\"" && swipes == 1,
            "The browser's focused option list receives its own key.");
        Evaluate(core, "document.activeElement.remove()");
        DevTools(core, "Emulation.setFocusEmulationEnabled", "{\"enabled\":false}");
        log.WriteLine("PASS Bilibili WebView2 trusted S, removed defaults, text input, actual Chromium IME composition, and focused option list.");
        log.Flush();

        var douyin = workType.GetMethod("Douyin").Invoke(null, new object[] { "7696252221914254630" });
        OpenWork(douyin, null, 12, "Douyin opens and decodes the public portrait work");
        var douyinPlayer = Field(player, "douyin");
        var douyinView = (FrameworkElement)Property(douyinPlayer, "View");
        var douyinCore = Field(Field(Field(douyinPlayer, "browser"), "browser"), "core");
        CheckPublicFit(douyinCore, "video[data-twinplay-douyin]", "contain", "douyin-portrait", output, log);
        Require(!douyinView.Focusable && !douyinView.IsHitTestVisible, "Douyin keeps playback surface input on the WPF layer.");
        var play = Find<Button>("TogglePlay");
        Click(play);
        Require(Press(play, Key.S) && swipes == 2 && roomActions.Contains("Pause:0:12"), "Douyin playback button then S uses the room action.");
        var interactions = Find<Button>("ShortMoreInteractions");
        Click(interactions);
        var menu = (ContextMenu)Field(player, "biliInteractionMenu");
        Require(menu != null && menu.IsOpen, "The real Douyin interaction menu opened.");
        menu.IsOpen = false;
        Pump();
        Require(Press(interactions, Key.S) && swipes == 3, "Shortcuts work again after the Douyin menu closes.");
        Require(Press(chrome, Key.Subtract) && Press(chrome, Key.M), "The Douyin audio shortcuts dispatch.");
        Wait(() => Evaluate(douyinCore, "(() => { const v = document.querySelector('video[data-twinplay-douyin]');" +
            "return v?.muted && Math.abs(v.volume - 0.95) < 0.001; })()") == "true", "Douyin applies mute and gain in the real video element", 5);
        log.WriteLine("PASS Real Douyin presentation uses WPF shortcuts after playback and interaction clicks and applies mute and 95% gain.");
    }

    private void OpenWork(object work, object source, long run, string description)
    {
        SetProbeWork(work, source, run);
        Wait(() => (double)Field(player, "duration") > 0, description, 55);
    }

    private void SetProbeWork(object work, object source, long run)
    {
        var emptyCinema = Type("CinemaPlaylist").GetField("Empty").GetValue(null);
        var shortState = Activator.CreateInstance(Type("ShortVideoState"), Enum.Parse(Type("ShortEndBehavior"), "Loop"),
            run, work, work == null ? Guid.Empty : Guid.NewGuid(), Enum.Parse(Type("ShortEndStatus"), "Idle"), Guid.Empty);
        var viewing = Activator.CreateInstance(Type("RoomViewingState"), Enum.Parse(Type("RoomMode"), "ShortVideo"), true,
            emptyCinema, 0L, false, shortState);
        var now = (double)Type("PlaybackState").GetProperty("Now").GetValue(null);
        var state = Activator.CreateInstance(Type("PlaybackState"), run, work != null, 0d, now, 1, run, run, false, 1, 1d, 0, 0, 0, viewing);
        Call(player, "SetState", state, source, false, false, false);
    }

    private void CheckPublicFit(object core, string selector, string fit, string name, string output, TextWriter log)
    {
        string read = "(() => {const v = [...document.querySelectorAll('" + selector +
            "')].find(v => v.videoWidth); if (!v) return null; const r = v.getBoundingClientRect();" +
            "const css = getComputedStyle(v); return [v.videoWidth,v.videoHeight,r.left,r.top,r.right,r.bottom," +
            "innerWidth,innerHeight,css.objectFit,css.objectPosition];})()";
        var surface = Find<Grid>("VideoSurface");
        var videoArea = Find<Grid>("VideoArea");
        var rect = Bounds(surface);
        var geometry = Evaluate(core, read);
        var fields = new JavaScriptSerializer().Deserialize<object[]>(geometry);
        bool portrait = fit == "contain";
        Require((Convert.ToInt32(fields[0]) < Convert.ToInt32(fields[1])) == portrait && (string)fields[8] == fit &&
            (string)fields[9] == "50% 50%", "Actual browser video orientation and centered CSS fit: " + geometry);
        Require(Convert.ToDouble(fields[2]) == 0 && Convert.ToDouble(fields[3]) == 0 &&
            Math.Abs(Convert.ToDouble(fields[4]) - Convert.ToDouble(fields[6])) <= 1 &&
            Math.Abs(Convert.ToDouble(fields[5]) - Convert.ToDouble(fields[7])) <= 1 && rect == Bounds(videoArea),
            "The native playback surface and media element fill the viewport bounds.");
        OpenEditor();
        Require(rect == Bounds(surface) && Evaluate(core, read) == geometry, "Opening shortcuts causes zero movement on all four edges.");
        SaveLayer(Path.Combine(output, name + "-overlay.png"));
        CloseEditor();
        Require(rect == Bounds(surface) && Evaluate(core, read) == geometry, "Closing shortcuts causes zero movement on all four edges.");
        var screenshot = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, string>>(
            DevTools(core, "Page.captureScreenshot", "{\"format\":\"png\"}"));
        File.WriteAllBytes(Path.Combine(output, name + "-video.png"), Convert.FromBase64String(screenshot["data"]));
        log.WriteLine("PASS {0} media size, element edges, viewport dimensions, fit and position {1}; all four edges unchanged through open and close.", name, geometry);
        log.Flush();
    }

    private static void BrowserKey(object core, string key, string code, int virtualKey, string text = null)
    {
        var args = new Dictionary<string, object> { { "key", key }, { "code", code }, { "windowsVirtualKeyCode", virtualKey },
            { "nativeVirtualKeyCode", virtualKey }, { "type", text == null ? "rawKeyDown" : "keyDown" } };
        if (text != null) args["text"] = text;
        var serializer = new JavaScriptSerializer();
        DevTools(core, "Input.dispatchKeyEvent", serializer.Serialize(args));
        args["type"] = "keyUp";
        args.Remove("text");
        DevTools(core, "Input.dispatchKeyEvent", serializer.Serialize(args));
    }

    private static string DevTools(object core, string method, string args)
    {
        return Await((Task<string>)Call(core, "CallDevToolsProtocolMethodAsync", method, args));
    }

    private static string Evaluate(object core, string script)
    {
        return Await((Task<string>)Call(core, "ExecuteScriptAsync", script));
    }

    private static string Await(Task<string> task)
    {
        Wait(() => task.IsCompleted, "Browser operation timed out", 8);
        return task.GetAwaiter().GetResult();
    }

    private static void Wait(Func<bool> ready, string description, int seconds)
    {
        var watch = Stopwatch.StartNew();
        while (!ready())
        {
            if (watch.Elapsed.TotalSeconds >= seconds)
                throw new TimeoutException(description);
            Pump();
            Thread.Sleep(25);
        }
    }

    private void Mode(string mode)
    {
        var cinema = Type("CinemaPlaylist").GetField("Empty").GetValue(null);
        if (mode == "Cinema")
            foreach (int slot in new[] { 1, 2, 3 })
                cinema = Call(cinema, "WithEntry", slot, Activator.CreateInstance(Type("CinemaEntry"), (long)(100 + slot), null));
        var shortState = Activator.CreateInstance(Type("ShortVideoState"), Enum.Parse(Type("ShortEndBehavior"), "Loop"),
            8L, null, Guid.Empty, Enum.Parse(Type("ShortEndStatus"), "Idle"), Guid.Empty);
        var viewing = Activator.CreateInstance(Type("RoomViewingState"), Enum.Parse(Type("RoomMode"), mode), true,
            cinema, mode == "Cinema" ? 102L : 0L, false, shortState);
        SetField(player, "state", Activator.CreateInstance(Type("PlaybackState"), 1L, false, 0d, 0d, 2, 8L, 1L, false, 3,
            1d, 90, 1, 3, viewing));
        SetField(player, "duration", 250d);
        var old = Field(player, "douyin") as IDisposable;
        if (old != null) old.Dispose();
        SetField(player, "douyin", mode == "ShortVideo" ? Activator.CreateInstance(Type("DouyinPlayer")) : null);
        Access(true);
        Pump();
    }

    private void Access(bool canControl)
    {
        SetField(player, "canControl", canControl);
        Call(player, "UpdateControls");
        var next = Find<Button>("ShortNext");
        next.Visibility = Field(player, "douyin") != null ? Visibility.Visible : Visibility.Collapsed;
        next.IsEnabled = canControl;
    }

    private void Request(object action, double value, long episode) { roomActions.Add(action + ":" + value + ":" + episode); }

    private void Bind(string action, int index, Key key, string expected)
    {
        var button = Slot(action, index);
        Click(button);
        Require(Press(button, key) && Equals(button.Content, expected), "Expected " + action + " to show " + expected + ", got " + button.Content);
    }

    private Button Slot(string action, int index)
    {
        return slots.Cast<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "Shortcut" + action + (index + 1));
    }

    private void OpenEditor()
    {
        Click(Find<Button>("ShowMore"));
        Click(Find<Button>("ShortcutSettings"));
        Pump();
    }

    private void CloseEditor()
    {
        Click(Find<Button>("CloseMore"));
        Pump();
    }

    private void SaveLayer(string path)
    {
        var size = new Rect(0, 0, chrome.ActualWidth, chrome.ActualHeight);
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
            draw.DrawRectangle(Brushes.Black, null, size);
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Render(chrome);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(path)) png.Save(file);
    }

    private static Rect Bounds(FrameworkElement element)
    {
        return new Rect(element.PointToScreen(new Point()), element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight)));
    }

    private static bool Press(UIElement target, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        target.RaiseEvent(args);
        return args.Handled;
    }

    private T Find<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }
    private Type Type(string name) { return app.GetType("TwinPlay." + name, true); }
    private static void Click(Button button)
    {
        button.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        { RoutedEvent = Mouse.PreviewMouseDownEvent });
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    private static object Property(object target, string name) { return target.GetType().GetProperty(name, Members).GetValue(target); }
    private static object Field(object target, string name) { return target.GetType().GetField(name, Members).GetValue(target); }
    private static void SetField(object target, string name, object value) { target.GetType().GetField(name, Members).SetValue(target, value); }
    private static object Call(object target, string name, params object[] args) { return target.GetType().GetMethod(name, Members).Invoke(target, args); }
    private static void Require(bool condition, string description) { if (!condition) throw new InvalidOperationException(description); }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
