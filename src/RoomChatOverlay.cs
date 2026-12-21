using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TwinPlay
{
    internal enum ChatAccess { Connecting, Ready, Reconnecting, Legacy }

    internal sealed class RoomChatOverlay
    {
        private static readonly Brush Mint = new SolidColorBrush(Color.FromRgb(182, 231, 209));
        private static readonly Brush Cinema = new SolidColorBrush(Color.FromArgb(218, 17, 26, 28));
        private static readonly FontFamily ChatFont = new FontFamily("Segoe UI, Microsoft YaHei UI, Segoe UI Emoji");
        private static readonly string[] Emoji = { "😂", "🥹", "❤️", "👀", "👍", "👏", "😭", "🎉" };
        private static readonly string[] Kaomoji = { "(・ω・)ノ", "(≧▽≦)", "(￣▽￣)", "( T_T )", "(ง •̀_•́)ง", "(づ｡◕‿‿◕｡)づ" };
        private static readonly string[] Samples =
        {
            "片头刚开始。", "我这边也看到了。", "听到汽笛了吗？", "车刚好进站。", "这段光线好漂亮 🌅", "再看一次？",
            "好呀 (・ω・)ノ", "一起看下一集！"
        };

        private readonly Grid chrome;
        private readonly Window window;
        private readonly FrameworkElement settingsPanel;
        private readonly double settingsWidth;
        private readonly Style buttonStyle;
        private readonly Canvas surface;
        private readonly StackPanel group = new StackPanel();
        private readonly StackPanel rows = new StackPanel();
        private readonly StackPanel composition = new StackPanel { Visibility = Visibility.Collapsed };
        private readonly Border form;
        private readonly TextBox input;
        private readonly TextBlock feedback, count;
        private readonly Popup fullMessage;
        private Border pressedRow;
        private readonly Border faces;
        private readonly Button send;
        private readonly WrapPanel faceChoices = new WrapPanel();
        private readonly DispatcherTimer expiration = new DispatcherTimer(DispatcherPriority.Normal);
        private readonly List<RoomChatEntry> history = new List<RoomChatEntry>();
        private readonly List<Border> latestRows = new List<Border>();
        private Func<Guid, string, bool> sendMessage;
        private Guid self, pendingToken;
        private string pendingText;
        private bool waitingForAck, supported, preview, imeComposing;
        private bool moving;
        private Point? dragStart;
        private Vector dragOffset;
        private double imeCommittedAt = double.NegativeInfinity;
        private ChatAccess access;

        public readonly RoomChatPreferences Preferences = new RoomChatPreferences();
        public event Action RoomChanged;
        public Guid RoomVisit { get; private set; }
        public bool CanExport { get { return RoomVisit != Guid.Empty && supported; } }
        public bool HasFocus { get { return composition.IsKeyboardFocusWithin; } }
        public bool ComposerOpen { get { return IsEditing; } }
        public bool CanOpenComposer { get { return RoomVisit != Guid.Empty && access == ChatAccess.Ready && surface.IsVisible; } }
        public FrameworkElement Composer { get { return composition; } }
        private bool IsEditing { get { return composition.Visibility == Visibility.Visible; } }

        public RoomChatOverlay(Grid chrome, Window window, Style buttonStyle, FrameworkElement settingsPanel)
        {
            this.chrome = chrome;
            this.window = window;
            this.buttonStyle = buttonStyle;
            this.settingsPanel = settingsPanel;
            settingsWidth = settingsPanel == null ? double.NaN : settingsPanel.Width;
            surface = new Canvas { ClipToBounds = true, Margin = new Thickness(0, 52, 0, 92) };
            AutomationProperties.SetAutomationId(surface, "RoomChat");
            Panel.SetZIndex(surface, 1);
            chrome.Children.Add(surface);
            surface.Children.Add(group);
            fullMessage = new Popup { Placement = PlacementMode.Top, AllowsTransparency = true,
                StaysOpen = false, Focusable = false, VerticalOffset = -3 };
            window.Deactivated += delegate { fullMessage.IsOpen = false; };
            group.Children.Add(rows);
            group.Children.Add(composition);
            surface.SizeChanged += delegate { FitToSurface(); };
            group.SizeChanged += delegate { Position(); };
            composition.SizeChanged += delegate(object sender, SizeChangedEventArgs args)
            {
                if (args.HeightChanged)
                    FitRows(args.NewSize.Height);
            };
            surface.MouseMove += MoveGroup;
            surface.PreviewMouseLeftButtonUp += EndDrag;
            surface.LostMouseCapture += delegate { StopDrag(); };
            expiration.Tick += delegate { Render(); };

            var fields = new DockPanel { LastChildFill = true };
            send = MakeButton("发送", "ChatSend", () => Submit());
            var picker = MakeButton("☺", "ChatFaces", ToggleFaces);
            AutomationProperties.SetName(picker, "表情与颜文字");
            picker.ToolTip = "表情与颜文字（也可用 Win + .）";
            DockPanel.SetDock(send, Dock.Right);
            DockPanel.SetDock(picker, Dock.Right);
            fields.Children.Add(send);
            fields.Children.Add(picker);
            input = new TextBox
            {
                FontFamily = ChatFont, MinHeight = 34, Padding = new Thickness(8, 2, 8, 2), MaxLength = RoomChatEntry.MaxLength,
                ToolTip = "Enter 发送，Esc 收起并保留草稿"
            };
            AutomationProperties.SetAutomationId(input, "ChatInput");
            AutomationProperties.SetName(input, "房间消息");
            InputMethod.SetIsInputMethodEnabled(input, true);
            input.TextChanged += delegate
            {
                int length = input.Text.Length;
                count.Text = length.ToString(CultureInfo.InvariantCulture) + " / " + input.MaxLength;
                count.Visibility = length >= input.MaxLength - 30 ? Visibility.Visible : Visibility.Collapsed;
                if (!waitingForAck)
                {
                    if (access == ChatAccess.Ready)
                        SetFeedback("");
                    UpdateSubmit();
                }
            };
            TextCompositionManager.AddPreviewTextInputStartHandler(input, delegate { imeComposing = true; });
            TextCompositionManager.AddPreviewTextInputUpdateHandler(input, delegate { imeComposing = true; });
            TextCompositionManager.AddPreviewTextInputHandler(input, delegate
            {
                if (imeComposing)
                    imeCommittedAt = PlaybackState.Now;
                imeComposing = false;
            });
            ViewerFocus.SetEditorArea(input, composition);
            input.LostKeyboardFocus += delegate { imeComposing = false; };
            fields.Children.Add(input);
            var handle = new Border
            {
                MinHeight = 16, Background = Brushes.Transparent, Cursor = Cursors.SizeAll,
                Child = new Border { Width = 27, Height = 3, CornerRadius = new CornerRadius(2), Background = Mint }
            };
            AutomationProperties.SetAutomationId(handle, "ChatDragHandle");
            AutomationProperties.SetName(handle, "拖动聊天位置");
            handle.PreviewMouseLeftButtonDown += BeginDrag;
            count = new TextBlock
            {
                Visibility = Visibility.Collapsed, Foreground = Mint, FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 3, 7, 0)
            };
            AutomationProperties.SetAutomationId(count, "ChatLength");
            var formFields = new StackPanel();
            formFields.Children.Add(handle);
            formFields.Children.Add(fields);
            formFields.Children.Add(count);
            form = new Border
            {
                Child = formFields, Background = Cinema, CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4, 2, 4, 4), Margin = new Thickness(0, 4, 0, 0)
            };
            form.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs args)
            {
                if (args.OriginalSource == form)
                    BeginDrag(sender, args);
            };
            form.QueryCursor += delegate(object sender, QueryCursorEventArgs args)
            {
                if (args.OriginalSource != form)
                    return;
                args.Cursor = Cursors.Hand;
                args.Handled = true;
            };
            AutomationProperties.SetAutomationId(form, "ChatForm");
            composition.Children.Add(form);
            feedback = new TextBlock
            {
                Foreground = Brushes.White, Background = Cinema, TextWrapping = TextWrapping.Wrap, FontSize = 13,
                Padding = new Thickness(7, 3, 7, 3), Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(feedback, "ChatFeedback");
            composition.Children.Add(feedback);

            var faceContent = new ScrollViewer
            {
                Content = faceChoices, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
            };
            for (int i = 0; i < Emoji.Length; i++)
                AddFace(Emoji[i], i);
            for (int i = 0; i < Kaomoji.Length; i++)
                AddFace(Kaomoji[i], Emoji.Length + i);
            faces = new Border
            {
                Child = faceContent, Background = Cinema, BorderBrush = Mint, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(4), Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(faces, "ChatFaceChoices");
            AutomationProperties.SetName(faces, "表情与颜文字");
            composition.Children.Add(faces);
            chrome.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((sender, args) =>
            {
                var origin = args.OriginalSource as DependencyObject;
                if (faces.IsVisible && !ViewerFocus.Within(origin, faces) && !ViewerFocus.Within(origin, picker))
                    HideFaces();
            }), true);
            window.Deactivated += delegate { HideFaces(); };
            SetFeedback("");
        }

        public void Bind(Guid member, Func<Guid, string, bool> send, ChatAccess initialAccess)
        {
            Clear();
            RoomVisit = Guid.NewGuid();
            self = member;
            sendMessage = send;
            SetAccess(initialAccess);
        }

        public void Clear()
        {
            RoomVisit = Guid.Empty;
            fullMessage.IsOpen = false;
            sendMessage = null;
            supported = preview = waitingForAck = false;
            UpdatePreviewPanel();
            pendingToken = Guid.Empty;
            pendingText = null;
            access = ChatAccess.Connecting;
            HideComposer();
            input.Text = "";
            input.IsReadOnly = false;
            history.Clear();
            Render();
            if (RoomChanged != null)
                RoomChanged();
        }

        public void SetAccess(ChatAccess next)
        {
            bool interrupted = waitingForAck && next == ChatAccess.Reconnecting;
            access = next;
            supported |= next == ChatAccess.Ready;
            if (next != ChatAccess.Ready)
                SetWaiting(false);
            SetFeedback(interrupted ? "发送未确认，草稿已保留。" : ConnectionMessage());
            if (RoomChanged != null)
                RoomChanged();
        }

        public void Receive(IEnumerable<RoomChatEntry> entries)
        {
            if (RoomVisit == Guid.Empty)
                return;
            foreach (var entry in entries)
            {
                history.Add(entry);
                if (entry.Sender != self || entry.Token != pendingToken)
                    continue;
                if (input.Text.Trim() == pendingText)
                {
                    input.Clear();
                    HideComposer();
                }
                pendingToken = Guid.Empty;
                pendingText = null;
                SetWaiting(false);
                SetFeedback(ConnectionMessage());
            }
            Render();
        }

        public void Export(string path) { RoomChatEntry.Export(path, history); }

        public void SetVideoActive(bool active)
        {
            surface.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (!active)
            {
                fullMessage.IsOpen = false;
                HideComposer();
            }
        }

        public void SetPreview(bool enabled)
        {
            if (preview == enabled)
                return;
            preview = enabled;
            if (enabled)
                HideComposer();
            UpdatePreviewPanel();
            Render();
        }

        public void UpdatePreferences()
        {
            Preferences.Save();
            Render();
        }

        public bool IsFromChat(DependencyObject element)
        {
            var visual = element as Visual;
            return visual != null && (visual == surface || surface.IsAncestorOf(visual));
        }

        public bool HandleComposerKey(KeyEventArgs args)
        {
            if (RoomVisit == Guid.Empty || Keyboard.Modifiers != ModifierKeys.None)
                return false;
            if (IsEditing && args.Key == Key.Escape)
            {
                if (imeComposing)
                    return false;
                if (faces.Visibility == Visibility.Visible)
                {
                    HideFaces();
                    input.Focus();
                }
                else
                    HideComposer();
                return true;
            }
            if (args.Key != Key.Enter || !input.IsKeyboardFocused)
                return false;
            if (!args.IsRepeat && !imeComposing && PlaybackState.Now - imeCommittedAt >= .065)
                Submit();
            return true;
        }

        public void OpenComposer()
        {
            if (RoomVisit == Guid.Empty || !surface.IsVisible)
                return;
            fullMessage.IsOpen = false;
            if (!IsEditing && !waitingForAck)
                SetFeedback(ConnectionMessage());
            composition.Visibility = Visibility.Visible;
            FitToSurface();
            if (!window.IsActive)
                window.Activate();
            input.Focus();
        }

        public void HideComposer()
        {
            if (HasFocus)
                Keyboard.Focus(chrome);
            faces.Visibility = Visibility.Collapsed;
            composition.Visibility = Visibility.Collapsed;
            FitToSurface();
            imeComposing = false;
            imeCommittedAt = double.NegativeInfinity;
        }

        private void Submit()
        {
            if (waitingForAck || imeComposing || string.IsNullOrWhiteSpace(input.Text))
                return;
            if (access != ChatAccess.Ready)
            {
                SetFeedback(ConnectionMessage());
                input.Focus();
                return;
            }
            string text;
            try { text = RoomChatEntry.Normalize(input.Text); }
            catch (ArgumentException)
            {
                SetFeedback("请输入有效的单行文字或表情（最多 300 字符）。");
                return;
            }
            if (pendingToken == Guid.Empty || pendingText != text)
            {
                pendingToken = Guid.NewGuid();
                pendingText = text;
            }
            HideFaces();
            if (sendMessage(pendingToken, text))
            {
                SetWaiting(true);
                SetFeedback("发送中…");
            }
            else
                SetFeedback("发送失败，草稿已保留。");
            input.Focus();
        }

        private void SetWaiting(bool value)
        {
            waitingForAck = value;
            input.IsReadOnly = value;
            UpdateSubmit();
        }

        private void UpdateSubmit() { send.IsEnabled = !waitingForAck && !string.IsNullOrWhiteSpace(input.Text); }

        private string ConnectionMessage()
        {
            switch (access)
            {
                case ChatAccess.Connecting: return "正在连接房间聊天…";
                case ChatAccess.Reconnecting: return "连接中断，草稿已保留，重连后可再发送。";
                case ChatAccess.Legacy: return "当前房主版本未开启房间聊天。";
                default: return "";
            }
        }

        private void SetFeedback(string value)
        {
            if (feedback.Text == value)
                return;
            feedback.Text = value;
            feedback.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            FitToSurface();
        }

        private Button MakeButton(string content, string id, Action action)
        {
            var button = new Button
            {
                Style = buttonStyle, Content = content, FontFamily = ChatFont,
                MinHeight = 28, MinWidth = 30, Padding = new Thickness(5, 1, 5, 1), Margin = new Thickness(2)
            };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += delegate { action(); };
            return button;
        }

        private void ToggleFaces()
        {
            if (waitingForAck)
                return;
            if (faces.Visibility == Visibility.Visible)
            {
                HideFaces();
                input.Focus();
            }
            else
            {
                faces.Visibility = Visibility.Visible;
                FitToSurface();
            }
        }

        private void AddFace(string value, int index)
        {
            faceChoices.Children.Add(MakeButton(value, "ChatFace" + index, () =>
            {
                if (waitingForAck || imeComposing)
                    return;
                var start = input.SelectionStart;
                if (input.Text.Length - input.SelectionLength + value.Length <= input.MaxLength)
                {
                    input.SelectedText = value;
                    input.Select(start + value.Length, 0);
                    input.Focus();
                }
                else
                    SetFeedback("消息已达到长度上限。");
            }));
        }

        public void HideFaces()
        {
            if (faces.Visibility == Visibility.Collapsed)
                return;
            faces.Visibility = Visibility.Collapsed;
            FitToSurface();
        }

        private void Render()
        {
            expiration.Stop();
            latestRows.Clear();
            double now = PlaybackState.Now;
            double next = double.PositiveInfinity;
            for (int i = Math.Max(0, history.Count - Preferences.Limit); i < history.Count; i++)
            {
                var entry = history[i];
                double expires = entry.ReceivedAt + Preferences.Lifetime;
                if (expires <= now)
                    continue;
                AddRow(entry.Name, entry.Text, "ChatRow" + entry.Sequence);
                next = Math.Min(next, expires);
            }
            if (!double.IsPositiveInfinity(next))
            {
                expiration.Interval = TimeSpan.FromSeconds(Math.Max(.01, next - now));
                expiration.Start();
            }
            if (preview && latestRows.Count == 0)
                for (int i = 0; i < Preferences.Limit; i++)
                    AddRow(i % 2 == 0 ? "山月" : "阿遥", Samples[i], "ChatPreviewRow" + (i + 1));
            FitToSurface();
        }

        private void AddRow(string name, string text, string id)
        {
            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MaxWidth = 90 });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            var nick = new TextBlock
            {
                Text = name, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Mint,
                FontFamily = ChatFont, FontWeight = FontWeights.SemiBold, FontSize = Preferences.FontSize * .88,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0)
            };
            var body = new TextBlock
            {
                Text = text, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.White,
                FontFamily = ChatFont, FontSize = Preferences.FontSize
            };
            Grid.SetColumn(body, 1);
            line.Children.Add(nick);
            line.Children.Add(body);
            var row = new Border
            {
                Child = line, Background = Cinema, CornerRadius = new CornerRadius(4),
                HorizontalAlignment = Preferences.Right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 4), Padding = new Thickness(8, 2, 8, 2), Cursor = Cursors.Hand
            };
            AutomationProperties.SetAutomationId(body, id);
            AutomationProperties.SetName(body, name + "：" + text);
            row.ToolTip = "点按阅读截断的消息 · 拖动可调整位置";
            row.PreviewMouseLeftButtonDown += BeginDrag;
            latestRows.Add(row);
        }

        private void FitToSurface()
        {
            group.MaxWidth = Math.Min(345, surface.ActualWidth * .82);
            composition.MinWidth = Math.Min(310, group.MaxWidth);
            var editorConstraint = new Size(composition.MinWidth, double.PositiveInfinity);
            form.Measure(editorConstraint);
            feedback.Measure(editorConstraint);
            // Leave room for the form and status first. Only the choices can scroll.
            faces.MaxHeight = Math.Max(0, Math.Floor(surface.ActualHeight) -
                Math.Ceiling(form.DesiredSize.Height) - Math.Ceiling(feedback.DesiredSize.Height));
            composition.Measure(editorConstraint);
            FitRows(IsEditing ? Math.Max(composition.DesiredSize.Height, composition.ActualHeight) : 0);
        }

        private void FitRows(double editorHeight)
        {
            var remaining = Math.Floor(surface.ActualHeight) - Math.Ceiling(editorHeight);
            var rowConstraint = new Size(group.MaxWidth, double.PositiveInfinity);
            int first = latestRows.Count;
            while (first > 0)
            {
                var row = latestRows[first - 1];
                row.Measure(rowConstraint);
                double height = Math.Ceiling(row.DesiredSize.Height);
                if (height > remaining)
                    break;
                remaining -= height;
                first--;
            }
            int count = latestRows.Count - first;
            if (rows.Children.Count != count || count > 0 && rows.Children[0] != latestRows[first])
            {
                if (fullMessage.IsOpen && !latestRows.GetRange(first, count).Contains(fullMessage.PlacementTarget as Border))
                    fullMessage.IsOpen = false;
                rows.Children.Clear();
                for (int i = first; i < latestRows.Count; i++)
                    rows.Children.Add(latestRows[i]);
            }
            Position();
        }

        private void Position()
        {
            Canvas.SetLeft(group, Math.Max(0, surface.ActualWidth - group.ActualWidth) * Preferences.X);
            Canvas.SetTop(group, Math.Max(0, surface.ActualHeight - group.ActualHeight) * Preferences.Y);
            if (preview && !moving)
                UpdatePreviewPanel();
        }

        private void UpdatePreviewPanel()
        {
            if (settingsPanel == null)
                return;
            // The drawer stays above stationary messages and moves away from the preview's nearer edge.
            settingsPanel.HorizontalAlignment = preview && Preferences.X > .5
                ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            settingsPanel.Width = preview ? 264 : settingsWidth;
        }

        private void BeginDrag(object sender, MouseButtonEventArgs args)
        {
            if (!surface.CaptureMouse())
                return;
            pressedRow = sender as Border;
            if (!latestRows.Contains(pressedRow))
                pressedRow = null;
            var at = args.GetPosition(surface);
            dragStart = at;
            dragOffset = at - new Point(Canvas.GetLeft(group), Canvas.GetTop(group));
            args.Handled = true;
        }

        private void MoveGroup(object sender, MouseEventArgs args)
        {
            if (!dragStart.HasValue)
                return;
            var at = args.GetPosition(surface);
            var movement = at - dragStart.Value;
            if (!moving && Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (!moving && preview)
                Panel.SetZIndex(surface, 3);
            moving = true;
            MoveGroupTo(at - dragOffset);
        }

        private void MoveGroupTo(Point position)
        {
            Preferences.X = Fraction(position.X, surface.ActualWidth - group.ActualWidth, Preferences.X);
            Preferences.Y = Fraction(position.Y, surface.ActualHeight - group.ActualHeight, Preferences.Y);
            Position();
        }

        private void EndDrag(object sender, MouseButtonEventArgs args)
        {
            if (!dragStart.HasValue)
                return;
            var row = moving ? null : pressedRow;
            surface.ReleaseMouseCapture();
            args.Handled = true;
            if (row != null && rows.Children.Contains(row))
                ShowFullMessage(row);
        }

        private void ShowFullMessage(Border row)
        {
            var line = (Grid)row.Child;
            var name = (TextBlock)line.Children[0];
            var body = (TextBlock)line.Children[1];
            var dpi = VisualTreeHelper.GetDpi(body).PixelsPerDip;
            var type = new Typeface(body.FontFamily, body.FontStyle, body.FontWeight, body.FontStretch);
            var text = new FormattedText(body.Text, CultureInfo.CurrentUICulture, body.FlowDirection,
                type, body.FontSize, body.Foreground, dpi);
            var nameType = new Typeface(name.FontFamily, name.FontStyle, name.FontWeight, name.FontStretch);
            var nick = new FormattedText(name.Text, CultureInfo.CurrentUICulture, name.FlowDirection,
                nameType, name.FontSize, name.Foreground, dpi);
            if (text.WidthIncludingTrailingWhitespace <= body.ActualWidth + 1 &&
                nick.WidthIncludingTrailingWhitespace <= name.ActualWidth + 1)
                return;
            var readable = new TextBlock { Text = name.Text + "：" + body.Text, FontFamily = ChatFont,
                FontSize = Preferences.FontSize, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
            var scroll = new ScrollViewer { Content = readable, Focusable = false,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = Math.Max(80, surface.ActualHeight * .7) };
            var card = new Border { Background = Cinema, BorderBrush = Mint, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7), Padding = new Thickness(9), Child = scroll, MaxWidth = group.MaxWidth };
            AutomationProperties.SetAutomationId(card, "ChatFullMessage");
            fullMessage.PlacementTarget = row;
            fullMessage.Child = card;
            fullMessage.IsOpen = true;
        }

        private void StopDrag()
        {
            dragStart = null;
            pressedRow = null;
            if (moving)
                Preferences.Save();
            moving = false;
            Panel.SetZIndex(surface, 1);
            if (preview)
                UpdatePreviewPanel();
        }

        private static double Fraction(double position, double travel, double fallback)
        {
            return travel <= 0 ? fallback : Math.Max(0, Math.Min(1, position / travel));
        }
    }
}
