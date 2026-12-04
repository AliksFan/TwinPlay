using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

internal static class ChatInputDriver
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static bool focusMovedToChrome;
    [STAThread]
    private static void Main()
    {
        string candidate = Environment.GetEnvironmentVariable("TP_CHAT_TEST_CANDIDATE");
        string profile = Environment.GetEnvironmentVariable("TWINPLAY_CHAT_DATA");
        Directory.CreateDirectory(profile);
        SetDllDirectory(Path.GetDirectoryName(candidate));
        var game = Assembly.LoadFrom(candidate);
        using (var sha = SHA256.Create())
        using (var file = File.OpenRead(game.Location))
            File.WriteAllText(Path.Combine(profile, "candidate-sha256.txt"), BitConverter.ToString(sha.ComputeHash(file)).Replace("-", ""));
        var input = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        input.Tick += delegate { CheckInput(profile); };
        input.Start();
        game.GetType("TwinPlay.Program", true).GetMethod("Main").Invoke(null, null);
    }

    private static void CheckInput(string profile)
    {
        var request = Path.Combine(profile, "input-request.txt");
        var response = Path.Combine(profile, "input-response.txt");
        if (!File.Exists(request) || Application.Current == null)
            return;
        var window = Application.Current.Windows.Cast<Window>().FirstOrDefault(item => item.Title == "TwinPlay 播放控件");
        var chrome = window == null ? null : window.Content as Grid;
        if (chrome == null || !chrome.IsVisible)
            return;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(request);
            File.Delete(request);
        }
        catch (IOException) { return; }
        string result = "ok";
        try
        {
            if (lines[0] == "open")
            {
                try { RaiseKey(chrome, Key.Enter); }
                catch (InvalidOperationException error)
                {
                    var main = Application.Current.MainWindow;
                    var chat = ResidentChat(Find<TextBox>(chrome, "ChatInput"));
                    throw new InvalidOperationException("Chat Enter route: room=" +
                        chat.GetType().GetProperty("RoomVisit").GetValue(chat, null) +
                        " more=" + ((Border)main.FindName("MorePanel")).IsVisible +
                        " sidebar=" + ((Border)main.FindName("MembersPanel")).IsVisible +
                        " danmaku=" + ((Border)main.FindName("DanmakuPanel")).IsVisible +
                        " modifiers=" + Keyboard.Modifiers, error);
                }
            }
            else if (lines[0] == "escape")
                RaiseKey(Find<TextBox>(chrome, "ChatInput"), Key.Escape);
            else if (lines[0] == "wake")
                chrome.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                {
                    RoutedEvent = Mouse.PreviewMouseDownEvent
                });
            else if (lines[0] == "send")
            {
                var input = Find<TextBox>(chrome, "ChatInput");
                if (!input.IsVisible)
                    RaiseKey(chrome, Key.Enter);
                if (!input.IsVisible)
                    throw new InvalidOperationException("Enter did not open chat.");
                if (lines.Length == 2)
                    input.Text = lines[1];
                var send = Find<Button>(chrome, "ChatSend");
                send.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, send));
            }
            else if (lines[0] == "export")
                ExportCurrentRoom(Find<TextBox>(chrome, "ChatInput"), lines[1]);
            else if (lines[0] == "size")
            {
                var main = Application.Current.MainWindow;
                main.Width = lines[1] == "min" ? main.MinWidth : 960;
                main.Height = lines[1] == "min" ? main.MinHeight : 640;
            }
            else if (lines[0] == "layout")
                CheckLayout(chrome, profile, lines[1]);
            else if (lines[0] == "placement")
                CheckPlacement(chrome, profile, lines[1]);
            else if (lines[0] == "numbers")
                CheckNumbers(chrome, profile, lines[1]);
            else if (lines[0] == "faces")
                CheckFaces(chrome, lines[1]);
            else if (lines[0] == "focus")
                ModelChatFocus(Find<TextBox>(chrome, "ChatInput"), chrome);
            else if (lines[0] == "type-after-idle")
                TypeAfterIdle(chrome, lines[1]);
            else if (lines[0] == "press-enter")
            {
                var input = Find<TextBox>(chrome, "ChatInput");
                if (Keyboard.FocusedElement != input)
                    throw new InvalidOperationException("The chat input lost focus before Enter.");
                RaiseKey(input, Key.Enter);
            }
            else
                throw new InvalidOperationException("Unknown isolated chat input.");
        }
        catch (Exception error) { result = error.ToString(); }
        string temporary = response + ".tmp";
        File.WriteAllText(temporary, result);
        File.Move(temporary, response);
    }

    private static void ExportCurrentRoom(TextBox input, string path)
    {
        // The non-input desktop cannot always confirm the shell dialog. Use the same
        // resident room and serializer after the test has opened and closed that dialog.
        var chat = ResidentChat(input);
        if (!(bool)chat.GetType().GetProperty("CanExport").GetValue(chat, null))
            throw new InvalidOperationException("Chat export is unavailable outside a supported room.");
        chat.GetType().GetMethod("Export").Invoke(chat, new object[] { path });
    }

    private static object ResidentChat(TextBox input)
    {
        var store = typeof(UIElement).GetProperty("EventHandlersStore", Members).GetValue(input, null);
        var handlers = (Array)store.GetType().GetMethod("GetRoutedEventHandlers", Members)
            .Invoke(store, new object[] { TextBox.TextChangedEvent });
        foreach (var info in handlers)
        {
            var handler = (Delegate)info.GetType().GetProperty("Handler", Members).GetValue(info, null);
            var target = handler.Target;
            if (target != null && target.GetType().FullName == "TwinPlay.RoomChatOverlay")
                return target;
        }
        throw new InvalidOperationException("Could not locate the resident chat session.");
    }

    private static void CheckLayout(Grid chrome, string profile, string scenario)
    {
        var input = Find<TextBox>(chrome, "ChatInput");
        var chat = ResidentChat(input);
        var type = chat.GetType();
        var surface = (Canvas)type.GetField("surface", Members).GetValue(chat);
        var group = (FrameworkElement)type.GetField("group", Members).GetValue(chat);
        var rows = (Panel)type.GetField("rows", Members).GetValue(chat);
        var down = scenario.Contains("bottom");
        input.Text = "小窗口草稿";
        type.GetMethod("SetFeedback", Members).Invoke(chat, new object[] { "连接中断，草稿已保留，重连后可再发送。" });
        int choices = 0;
        if (scenario.EndsWith("faces", StringComparison.Ordinal))
        {
            Click(Find<Button>(chrome, "ChatFaces"));
            choices = 14;
        }
        chrome.UpdateLayout();
        DragTo(chrome, surface, group, Find<Border>(chrome, "ChatForm"), .5, down ? 1 : 0, true);
        var bounds = new Rect(new Point(0, 0), surface.RenderSize);
        string[] controls = { "ChatInput", "ChatSend", "ChatFaces", "ChatFeedback" };
        double expectedTop = down ? Math.Max(0, bounds.Height - group.ActualHeight) : 0;
        bool fits = Math.Abs(expectedTop - Canvas.GetTop(group)) <= 1 && group.ActualHeight <= bounds.Height + 1;
        var geometry = new List<string> { "groupHeight=" + group.ActualHeight + " expectedTop=" + expectedTop + " fits=" + fits };
        foreach (var id in controls)
        {
            var element = Find<FrameworkElement>(chrome, id);
            var rect = element.TransformToAncestor(surface).TransformBounds(new Rect(new Point(0, 0), element.RenderSize));
            var middle = rect.Location + new Vector(rect.Width / 2, rect.Height / 2);
            var hit = surface.InputHitTest(middle) as DependencyObject;
            bool inside = element.IsVisible && rect.Width > 0 && rect.Height > 0 &&
                new Rect(-1, -1, bounds.Width + 2, bounds.Height + 2).Contains(rect);
            bool usable = inside && (id == "ChatFeedback" || HitBelongsTo(element, hit));
            geometry.Add(id + " " + rect.ToString(CultureInfo.InvariantCulture) + " usable=" + usable);
            fits &= usable;
        }
        var visible = rows.Children.Cast<Border>().Select(row =>
            AutomationProperties.GetAutomationId(((Grid)row.Child).Children[1]).Substring(7)).ToArray();
        for (int i = 0; i < choices; i++)
        {
            var option = Find<Button>(chrome, "ChatFace" + i);
            var choicePanel = (WrapPanel)type.GetField("faceChoices", Members).GetValue(chat);
            var scroll = (ScrollViewer)choicePanel.Parent;
            var optionTop = option.TranslatePoint(new Point(), choicePanel).Y;
            if (optionTop < scroll.VerticalOffset || optionTop + option.ActualHeight > scroll.VerticalOffset + scroll.ViewportHeight)
                scroll.ScrollToVerticalOffset(optionTop);
            surface.UpdateLayout();
            var middle = option.TranslatePoint(new Point(option.ActualWidth / 2, option.ActualHeight / 2), surface);
            var hit = surface.InputHitTest(middle) as DependencyObject;
            bool usable = HitBelongsTo(option, hit);
            geometry.Add("ChatFace" + i + " center=" + middle + " scroll=" + scroll.VerticalOffset +
                "/" + scroll.ScrollableHeight + " usable=" + usable);
            fits &= usable;
        }
        if (choices > 0)
        {
            Find<Button>(chrome, "ChatFace0").BringIntoView();
            surface.UpdateLayout();
        }
        File.WriteAllLines(Path.Combine(profile, scenario + ".txt"), new[]
        {
            "chrome=" + chrome.RenderSize.ToString(CultureInfo.InvariantCulture),
            "safe=" + bounds.Size.ToString(CultureInfo.InvariantCulture),
            "groupY=" + Canvas.GetTop(group).ToString(CultureInfo.InvariantCulture),
            "rows=" + string.Join(",", visible)
        }.Concat(geometry));
        if (!fits)
            throw new InvalidOperationException("Chat controls are clipped or fail hit testing: " + string.Join("; ", geometry));
        int first = 9 - visible.Length;
        if (!visible.SequenceEqual(Enumerable.Range(first, visible.Length).Select(number => number.ToString(CultureInfo.InvariantCulture))))
            throw new InvalidOperationException("The visible rows are not the latest contiguous suffix.");
        if (!scenario.StartsWith("min", StringComparison.Ordinal) && choices == 0 && visible.Length != 8)
            throw new InvalidOperationException("The normal video area should still show all eight chat rows.");
    }

    private static void CheckPlacement(Grid chrome, string profile, string scenario)
    {
        var input = Find<TextBox>(chrome, "ChatInput");
        var chat = ResidentChat(input);
        var type = chat.GetType();
        var surface = (Canvas)type.GetField("surface", Members).GetValue(chat);
        var group = (FrameworkElement)type.GetField("group", Members).GetValue(chat);
        var rows = (Panel)type.GetField("rows", Members).GetValue(chat);
        var preferences = type.GetField("Preferences", Members).GetValue(chat);
        var right = (bool)preferences.GetType().GetField("Right").GetValue(preferences);
        bool composer = scenario.Contains("composer");
        bool preview = scenario.Contains("preview");
        var notes = new List<string>();
        chrome.UpdateLayout();
        if ((!composer && rows.Children.Count == 0) || composer && !input.IsVisible)
            throw new InvalidOperationException("No drag content for " + scenario + ": preview=" +
                type.GetField("preview", Members).GetValue(chat) + " chrome=" + chrome.RenderSize +
                " safe=" + Bounds(surface, chrome) + " input=" + input.IsVisible);
        notes.Add("chrome=" + chrome.RenderSize + " safe=" + Bounds(surface, chrome) +
            " dpi=" + VisualTreeHelper.GetDpi(chrome).PixelsPerInchX + " alignRight=" + right);
        var initial = Bounds(group, chrome);
        var safe = Bounds(surface, chrome);
        var savedX = (double)preferences.GetType().GetField("X").GetValue(preferences);
        var savedY = (double)preferences.GetType().GetField("Y").GetValue(preferences);
        if (Math.Abs(initial.Left - safe.Left - (safe.Width - initial.Width) * savedX) > 1.1 ||
            Math.Abs(initial.Top - safe.Top - (safe.Height - initial.Height) * savedY) > 1.1)
            throw new InvalidOperationException("The window change did not preserve normalized placement.");
        notes.Add("beforeDrag=" + initial + " savedX=" + savedX + " savedY=" + savedY);
        foreach (var fraction in new[] { 0d, .5, 1d })
        {
            var handle = composer ? Find<Border>(chrome, "ChatForm") :
                rows.Children.Cast<Border>().OrderByDescending(row => row.ActualWidth).First();
            bool dragged = DragTo(chrome, surface, group, handle, fraction, fraction, composer);
            var area = Bounds(surface, chrome);
            var box = Bounds(handle, chrome);
            var block = Bounds(group, chrome);
            double tolerance = 1.1 / VisualTreeHelper.GetDpi(chrome).DpiScaleX;
            double x = area.Left + (area.Width - block.Width) * fraction;
            double y = area.Top + (area.Height - block.Height) * fraction;
            if (Math.Abs(block.Left - x) > tolerance || Math.Abs(block.Top - y) > 1.1 ||
                fraction == 0 && Math.Abs(box.Left - area.Left) > tolerance ||
                fraction == 1 && Math.Abs(box.Right - area.Right) > tolerance)
                throw new InvalidOperationException(scenario + " at " + fraction + ": handle=" + box +
                    " group=" + block + " expected=" + x + "," + y + " area=" + area);
            notes.Add("drag=" + dragged + " fraction=" + fraction + " handle=" + box + " group=" + block);
            foreach (Border row in rows.Children)
            {
                var rowBox = Bounds(row, chrome);
                double difference = right ? block.Right - rowBox.Right : rowBox.Left - block.Left;
                if (Math.Abs(difference) > tolerance)
                    throw new InvalidOperationException("Dragging changed message alignment.");
            }
            if ((bool)preferences.GetType().GetField("Right").GetValue(preferences) != right)
                throw new InvalidOperationException("Dragging changed the saved alignment.");
            if (preview)
            {
                var ids = new[] { "ChatSize", "ChatSizeInput", "ChatLifetime", "ChatLifetimeInput",
                    "ChatLimit", "ChatLimitInput", "ChatAlign0", "ChatAlign1", "ChatExport", "CloseMore" };
                foreach (string id in ids)
                {
                    var entry = Find<FrameworkElement>(chrome, id);
                    entry.BringIntoView();
                    chrome.UpdateLayout();
                    var rect = Bounds(entry, chrome);
                    var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
                    if (!entry.IsVisible || !HitBelongsTo(entry, chrome.InputHitTest(center) as DependencyObject))
                        throw new InvalidOperationException("Preview hides a setting: " + id + " at " + center);
                }
                ((ScrollViewer)Application.Current.MainWindow.FindName("SettingsScroll")).ScrollToTop();
                chrome.UpdateLayout();
            }
        }
        File.WriteAllLines(Path.Combine(profile, scenario + ".txt"), notes);
    }

    private static bool DragTo(Grid chrome, Canvas surface, FrameworkElement group, FrameworkElement handle,
        double x, double y, bool form)
    {
        var area = Bounds(surface, chrome);
        var block = Bounds(group, chrome);
        var box = Bounds(handle, chrome);
        var delta = new Point(area.Left + Math.Max(0, area.Width - block.Width) * x,
            area.Top + Math.Max(0, area.Height - block.Height) * y) - block.TopLeft;
        if (Math.Abs(delta.X) < 1 && Math.Abs(delta.Y) < 1)
            return false;
        delta.X += x == 0 ? -2 : x == 1 ? 2 : 0;
        delta.Y += y == 0 ? -2 : y == 1 ? 2 : 0;
        foreach (double part in new[] { .5, .8, .2, .95, .05 })
        {
            var down = new Point(box.Left + box.Width * part, box.Top + (form ? 3 : box.Height / 2));
            var hit = chrome.InputHitTest(down) as DependencyObject;
            if (form ? hit != handle : !HitBelongsTo(handle, hit))
                continue;
            ChatWpfPointer.Drag(chrome, handle, surface, down, down + delta);
            return true;
        }
        throw new InvalidOperationException("Cannot hit drag handle " + box + " at current position " + block);
    }

    private static Rect Bounds(FrameworkElement element, Visual root)
    {
        return element.TransformToAncestor(root).TransformBounds(new Rect(new Point(), element.RenderSize));
    }

    private static void CheckNumbers(Grid chrome, string profile, string phase)
    {
        var names = new[] { "ChatSize", "ChatLifetime", "ChatLimit" };
        var minimums = new[] { 12, 3, 1 };
        var maximums = new[] { 24, 30, 8 };
        var desired = new[] { 17, 11, 5 };
        var notes = new List<string>();
        for (int i = 0; i < names.Length; i++)
        {
            var slider = Find<Slider>(chrome, names[i]);
            var input = Find<TextBox>(chrome, names[i] + "Input");
            var text = desired[i].ToString(CultureInfo.InvariantCulture);
            if (slider.Minimum != minimums[i] || slider.Maximum != maximums[i] || slider.TickFrequency != 1 ||
                slider.SmallChange != 1 || !slider.IsSnapToTickEnabled)
                throw new InvalidOperationException("Unexpected slider range: " + names[i]);
            if (phase == "edit")
            {
                Focus(slider);
                double previous = slider.Value;
                PreviewThenKeyDown(slider, Key.Right);
                if (slider.Value != previous + 1 || input.Text != slider.Value.ToString(CultureInfo.InvariantCulture))
                    throw new InvalidOperationException("Slider arrow failed to step and update its field: " + names[i]);
                PreviewThenKeyDown(slider, Key.Left);
                if (slider.Value != previous)
                    throw new InvalidOperationException("Slider left key did not step back: " + names[i]);
                PreviewThenKeyDown(slider, Key.O);
                slider.ApplyTemplate();
                var track = (Track)slider.Template.FindName("PART_Track", slider);
                double step = (track.ActualWidth - track.Thumb.ActualWidth) / (slider.Maximum - slider.Minimum);
                track.Thumb.RaiseEvent(new DragDeltaEventArgs(step, 0) { RoutedEvent = Thumb.DragDeltaEvent });
                if (slider.Value != previous + 1 || input.Text != slider.Value.ToString(CultureInfo.InvariantCulture))
                    throw new InvalidOperationException("Slider thumb drag failed to snap and update its field: " + names[i]);
                Focus(input);
                input.SelectAll();
                foreach (char digit in text)
                    Type(input, digit.ToString());
                if (slider.Value != desired[i] || input.Text != text || input.CaretIndex != text.Length)
                    throw new InvalidOperationException("Editing did not preserve the caret and update the slider: " + names[i]);
                foreach (var invalid in new[] { "", " ", "abc", "1.5", "999", "-1" })
                {
                    input.SelectAll();
                    if (invalid.Length == 0)
                        input.SelectedText = "";
                    else
                        Paste(input, invalid);
                    if (input.Text != invalid || slider.Value != desired[i])
                        throw new InvalidOperationException("A partial draft was overwritten or sent to the slider: " + invalid);
                    RaiseKey(input, Key.Enter);
                    if (input.Text != text)
                        throw new InvalidOperationException("Enter did not restore the last valid integer.");
                }
                input.SelectAll();
                Paste(input, "  " + text + " ");
                Focus(slider);
                if (input.Text != text)
                    throw new InvalidOperationException("Blur did not normalize the value.");
                Focus(input);
                RaiseKey(input, Key.Up);
                if (slider.Value != desired[i] + 1)
                    throw new InvalidOperationException("Input Up did not step the slider.");
                RaiseKey(input, Key.Down);
            }
            if (slider.Value != desired[i] || input.Text != text)
                throw new InvalidOperationException("Display settings do not show the expected value: " + names[i]);
            notes.Add(names[i] + "=" + text);
        }
        var row = Find<TextBlock>(chrome, "ChatPreviewRow1");
        bool fifth = Find<TextBlock>(chrome, "ChatPreviewRow5") != null;
        bool sixth = Find<TextBlock>(chrome, "ChatPreviewRow6") != null;
        if (row == null || row.FontSize != 17 || !fifth || sixth)
            throw new InvalidOperationException("Settings preview did not apply size and count: first size=" +
                (row == null ? "missing" : row.FontSize.ToString()) + ", fifth=" + fifth + ", sixth=" + sixth);
        notes.Add("previewSize=" + row.FontSize + " previewRows=5");
        File.WriteAllLines(Path.Combine(profile, "numbers-" + phase + ".txt"), notes);
    }

    private static void CheckFaces(Grid chrome, string phase)
    {
        var picker = Find<Button>(chrome, "ChatFaces");
        var input = Find<TextBox>(chrome, "ChatInput");
        var panel = Find<Border>(chrome, "ChatFaceChoices");
        if (phase == "show")
        {
            input.Text = "中 文";
            input.Select(1, 0);
            Click(picker);
            chrome.UpdateLayout();
            if (!panel.IsVisible || Find<Button>(chrome, "ChatEmojiTab") != null ||
                Find<Button>(chrome, "ChatKaomojiTab") != null || Find<Button>(chrome, "ChatFace13") == null)
                throw new InvalidOperationException("Expected a single panel containing every choice.");
            return;
        }
        foreach (var id in new[] { "ChatFace2", "ChatFace8" })
        {
            var option = Find<Button>(chrome, id);
            option.BringIntoView();
            chrome.UpdateLayout();
            var box = Bounds(option, chrome);
            var center = new Point(box.X + box.Width / 2, box.Y + box.Height / 2);
            if (!HitBelongsTo(option, chrome.InputHitTest(center) as DependencyObject))
                throw new InvalidOperationException("Choice hit target is clipped: " + id);
            Click(option);
            if (id == "ChatFace2")
            {
                if (input.Text != "中❤️ 文" || input.CaretIndex != 3 || panel.IsVisible)
                    throw new InvalidOperationException("Emoji did not insert at the caret.");
                Click(picker);
            }
        }
        if (input.Text != "中❤️(・ω・)ノ 文" || input.CaretIndex != 9 || panel.IsVisible)
            throw new InvalidOperationException("Kaomoji did not insert at the caret after the emoji.");
        Focus(input);
        Type(input, "后");
        if (input.Text != "中❤️(・ω・)ノ后 文")
            throw new InvalidOperationException("Typing did not resume after insertion.");
    }

    private static void Click(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button)); }

    private static void Focus(UIElement element)
    {
        typeof(KeyboardDevice).GetMethod("ChangeFocus", Members)
            .Invoke(Keyboard.PrimaryDevice, new object[] { element, Environment.TickCount });
    }

    private static void Type(UIElement target, string text)
    {
        TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, target, text));
    }

    private static void Paste(TextBox target, string text)
    {
        // Exercise the editor's paste worker with an in-memory payload, keeping the shared clipboard untouched.
        var editor = typeof(TextBoxBase).GetProperty("TextEditor", Members).GetValue(target, null);
        var paste = typeof(TextBox).Assembly.GetType("System.Windows.Documents.TextEditorCopyPaste")
            .GetMethod("_DoPaste", BindingFlags.Static | BindingFlags.NonPublic);
        if (!(bool)paste.Invoke(null, new[] { editor, new DataObject(DataFormats.UnicodeText, text), (object)false }))
            throw new InvalidOperationException("The WPF paste worker rejected a plain-text payload.");
    }

    private static void PreviewThenKeyDown(UIElement target, Key key)
    {
        var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        target.RaiseEvent(input);
        if (input.Handled)
            throw new InvalidOperationException("Preview intercepted a slider key: " + key);
        input.RoutedEvent = Keyboard.KeyDownEvent;
        target.RaiseEvent(input);
    }

    private static bool HitBelongsTo(Visual element, DependencyObject hit)
    {
        while (hit is ContentElement)
        {
            var content = hit as FrameworkContentElement;
            hit = ContentOperations.GetParent((ContentElement)hit) ?? (content == null ? null : content.Parent);
        }
        return hit == element || hit is Visual && element.IsAncestorOf(hit);
    }

    private static void ModelChatFocus(TextBox input, Grid chrome)
    {
        if (!input.IsVisible)
            throw new InvalidOperationException("Chat must be open before assigning WPF focus.");
        // The desktop stays inactive. Seed only the managed keyboard device, not Win32 focus.
        typeof(KeyboardDevice).GetMethod("ChangeFocus", Members)
            .Invoke(Keyboard.PrimaryDevice, new object[] { input, Environment.TickCount });
        if (!input.IsKeyboardFocused || !chrome.IsKeyboardFocusWithin)
            throw new InvalidOperationException("The WPF keyboard focus fixture was not established.");
        focusMovedToChrome = false;
        input.PreviewLostKeyboardFocus += delegate(object sender, KeyboardFocusChangedEventArgs change)
        {
            focusMovedToChrome |= change.NewFocus == chrome;
        };
    }

    private static void TypeAfterIdle(Grid chrome, string expected)
    {
        var input = Find<TextBox>(chrome, "ChatInput");
        var controls = (FrameworkElement)(Application.Current.MainWindow.FindName("PlaybackBar"));
        if (controls.Visibility != Visibility.Collapsed || focusMovedToChrome || Keyboard.FocusedElement != input)
            throw new InvalidOperationException("Idle state: controls=" + controls.Visibility +
                " focus=" + (Keyboard.FocusedElement == input) + " movedToChrome=" + focusMovedToChrome);
        var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input), Environment.TickCount, Key.Space)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, input, "有"));
        input.RaiseEvent(key);
        if (key.Handled)
            throw new InvalidOperationException("Playback consumed the chat space key.");
        TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, input, " 空格"));
        if (input.Text != expected)
            throw new InvalidOperationException("WPF typed draft differs: " + input.Text);
    }

    private static void RaiseKey(UIElement target, Key key)
    {
        var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        target.RaiseEvent(input);
        if (!input.Handled)
            throw new InvalidOperationException(key + " was not handled by the production input route.");
    }

    private static T Find<T>(DependencyObject root, string id) where T : DependencyObject
    {
        var match = root as T;
        if (match != null && AutomationProperties.GetAutomationId(root) == id)
            return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Find<T>(VisualTreeHelper.GetChild(root, i), id);
            if (child != null)
                return child;
        }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectory(string path);
}
