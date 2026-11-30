using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private static readonly double[] PlaybackRates = { 0.5, 0.75, 1, 1.25, 1.5, 1.75, 2 };
        private const string SpeakerBody = "M1,7 H5 L10,3 V17 L5,13 H1 Z ";
        private static readonly Geometry Speaker = Geometry.Parse(SpeakerBody + "M13,7 Q16,10 13,13 M16,4 Q22,10 16,16");
        private static readonly Geometry SilentSpeaker = Geometry.Parse(SpeakerBody + "M13,7 L19,13 M19,7 L13,13");
        private const string Repeat = "M1,9 V7 A3,3 0 0 1 4,4 H17 M14,1 L17,4 14,7 M17,9 V11 A3,3 0 0 1 14,14 H1 M4,11 L1,14 4,17";
        private static readonly Geometry AutoOn = Geometry.Parse(Repeat);
        private static readonly Geometry AutoOff = Geometry.Parse(Repeat + " M1,1 L17,17");
        private static readonly Geometry PlayIcon = Geometry.Parse("M4,2 L16,9 4,16 Z");
        private static readonly Geometry PauseIcon = Geometry.Parse("M3,2 H7 V16 H3 Z M11,2 H15 V16 H11 Z");
        private static readonly Geometry ExpandIcon = Geometry.Parse("M7,2 H2 V7 M11,2 H16 V7 M16,11 V16 H11 M2,11 V16 H7");
        private static readonly Geometry ShrinkIcon = Geometry.Parse("M2,7 H7 V2 M11,2 V7 H16 M16,11 H11 V16 M7,16 V11 H2");
        private static readonly Brush SurfaceInput = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        private Window mainWindow;
        private Grid videoArea, chrome, sourceBar, volumeControl;
        private Border sidebar, morePanel, roomFeedback, volumeFlyout;
        private PlaybackOverlay overlay;
        private PlayerWindowChrome windowChrome;
        private Button audioButton, muteButton, autoAdvance, rateButton, skipSettings, subtitles, moreSubtitles,
            danmakuButton, fullscreenButton, moreButton, returnFromWeb;
        private Path speakerIcon, autoAdvanceIcon, playIcon, fullscreenIcon;
        private TextBlock volumeLabel;
        private Slider volume;
        private bool muted, keyboardNavigation;
        private double lastActivity, feedbackUntil;
        private Point? lastPointer;
        private MenuItem[] rateItems;
        private ContextMenu subtitleMenu;

        private T Find<T>(string key) where T : FrameworkElement
        {
            return (T)mainWindow.FindName(key);
        }

        private void InitializePlayerControls(Window window)
        {
            mainWindow = window;
            videoArea = Find<Grid>("VideoArea");
            chrome = Find<Grid>("MovieChrome");
            videoArea.Children.Remove(chrome);
            overlay = new PlaybackOverlay(window, videoArea, chrome);
            windowChrome = new PlayerWindowChrome(window, videoArea, chrome);
            sourceBar = Find<Grid>("SourceBar");
            sidebar = Find<Border>("MembersPanel");
            morePanel = Find<Border>("MorePanel");
            roomFeedback = Find<Border>("RoomFeedback");
            audioButton = Find<Button>("AudioOptions");
            muteButton = Find<Button>("MuteAudio");
            speakerIcon = Find<Path>("SpeakerIcon");
            playIcon = Find<Path>("PlayIcon");
            fullscreenIcon = Find<Path>("FullscreenIcon");
            volume = Find<Slider>("AudioVolume");
            volumeControl = Find<Grid>("VolumeControl");
            volumeFlyout = Find<Border>("VolumeFlyout");
            volumeLabel = Find<TextBlock>("AudioVolumeLabel");
            autoAdvance = Find<Button>("AutoAdvance");
            autoAdvanceIcon = Find<Path>("AutoAdvanceIcon");
            rateButton = Find<Button>("PlaybackRate");
            skipSettings = Find<Button>("SkipSettings");
            subtitles = Find<Button>("Subtitles");
            moreSubtitles = Find<Button>("MoreSubtitles");
            danmakuButton = Find<Button>("Danmaku");
            fullscreenButton = Find<Button>("Fullscreen");
            moreButton = Find<Button>("ShowMore");
            returnFromWeb = Find<Button>("ReturnFromWeb");

            volumeControl.MouseEnter += delegate { UpdateVolumeFlyout(); };
            volumeControl.MouseLeave += delegate { UpdateVolumeFlyout(); };
            volumeControl.IsKeyboardFocusWithinChanged += delegate { UpdateVolumeFlyout(); };
            audioButton.Click += delegate
            {
                volumeFlyout.Visibility = Visibility.Visible;
                volume.Focus();
            };
            autoAdvance.Click += delegate
            {
                if (state != null)
                    RequestRoomControl(PlaybackAction.SetAutoAdvance, state.AutoAdvance ? 0 : 1);
            };
            moreButton.Click += delegate { ToggleMore(); };
            Find<Button>("CloseMore").Click += delegate { CloseMore(moreButton); };
            Find<Button>("ShowMembers").Click += delegate { CloseMore(); CloseDanmaku(); };
            Find<Button>("ShowEpisodes").Click += delegate { CloseMore(); CloseDanmaku(); };
            returnFromWeb.Click += delegate { ToggleWebSettings(); };
            muteButton.Click += delegate { muted = !muted; ApplyAudio(); UpdateAudioButton(); };
            volume.IsMoveToPointEnabled = true;
            volume.ValueChanged += delegate { ApplyAudio(); UpdateAudioButton(); };
            skipSettings.Click += delegate { EditSkipDuration(); };
            subtitles.Click += delegate { OpenSubtitleMenu(subtitles); };
            moreSubtitles.Click += delegate { OpenSubtitleMenu(moreSubtitles); };
            InitializeDanmakuPanel();
            danmakuButton.Click += delegate { OpenDanmaku(); };
            fullscreenButton.Click += delegate { SetFullscreen(!windowChrome.Fullscreen); };
            fullscreenIcon.Data = ExpandIcon;
            rateButton.ContextMenu = NewMenu(rateButton);
            rateItems = new MenuItem[PlaybackRates.Length];
            for (int i = 0; i < PlaybackRates.Length; i++)
            {
                double rate = PlaybackRates[i];
                rateItems[i] = AddMenuItem(rateButton.ContextMenu, RateLabel(rate),
                    () => RequestRoomControl(PlaybackAction.SetRate, rate));
            }
            rateButton.Click += delegate { rateButton.ContextMenu.IsOpen = true; };
            mainWindow.PreviewKeyDown += OnPlayerKey;
            overlay.Window.PreviewKeyDown += OnPlayerKey;
            chrome.PreviewMouseMove += OnPointerMove;
            chrome.PreviewMouseDown += delegate
            {
                keyboardNavigation = false;
                UpdateVolumeFlyout();
                ShowPlaybackControls();
            };
            chrome.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs args)
            {
                if (args.OriginalSource != chrome)
                    return;
                chrome.Focus();
                if (args.ClickCount == 2)
                    SetFullscreen(!windowChrome.Fullscreen);
                else
                    windowChrome.BeginCaptionDrag(args);
                args.Handled = true;
            };
            videoArea.SizeChanged += delegate
            {
                bool wide = videoArea.ActualWidth >= 630;
                subtitles.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
            };
            UpdateAudioButton();
        }

        public void ShowCinema()
        {
            overlay.SetEnabled(true);
            ShowPlaybackControls();
            timer.Start();
        }

        public void ShowRoomFeedback(string text, Brush foreground)
        {
            var label = Find<TextBlock>("RoomFeedbackText");
            label.Foreground = foreground;
            label.Text = text;
            feedbackUntil = PlaybackState.Now + 4;
            roomFeedback.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ToggleMore(Control focus = null)
        {
            CloseDanmaku();
            if (morePanel.IsVisible)
            {
                CloseMore(moreButton);
                return;
            }
            sidebar.Visibility = Visibility.Collapsed;
            morePanel.Visibility = Visibility.Visible;
            (focus ?? Find<Button>("CloseMore")).Focus();
        }

        private void CloseMore(Control focus = null)
        {
            if (!morePanel.IsVisible)
                return;
            morePanel.Visibility = Visibility.Collapsed;
            if (focus != null)
                focus.Focus();
            ShowPlaybackControls();
        }

        private void DismissPanels()
        {
            sidebar.Visibility = Visibility.Collapsed;
            CloseMore();
            CloseDanmaku();
            rateButton.ContextMenu.IsOpen = false;
            if (subtitleMenu != null)
                subtitleMenu.IsOpen = false;
        }

        private void SetOfficialPage(bool open)
        {
            DismissPanels();
            chrome.Background = open ? Brushes.Transparent : SurfaceInput;
            sourceBar.Visibility = Visibility.Visible;
            playbackBar.Visibility = Find<Border>("SourceTitle").Visibility =
                Find<StackPanel>("RoomEpisodeCommands").Visibility = Find<Border>("WindowCommandDivider").Visibility =
                open ? Visibility.Collapsed : Visibility.Visible;
            returnFromWeb.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (!open)
                ShowPlaybackControls();
        }

        private void OnPointerMove(object sender, MouseEventArgs args)
        {
            var position = args.GetPosition(chrome);
            if (lastPointer == position)
                return;
            lastPointer = position;
            if (web != null && web.Settings)
                return;
            if (keyboardNavigation && chrome.IsKeyboardFocusWithin && !volumeControl.IsMouseOver)
                Keyboard.Focus(chrome);
            keyboardNavigation = false;
            UpdateVolumeFlyout();
            ShowPlaybackControls();
        }

        private void TogglePlayback()
        {
            if (CanOperate)
                RequestRoomControl(state.Playing ? PlaybackAction.Pause : PlaybackAction.Play, 0);
        }

        private void RequestRoomControl(PlaybackAction action, double value)
        {
            if (!holdingForSolo && canControl && state != null)
                request(action, value, state.EpisodeRun);
        }

        private void OnPlayerKey(object sender, KeyEventArgs args)
        {
            if (sender == overlay.Window && args.Key == Key.System && args.SystemKey == Key.F4 &&
                (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
            {
                args.Handled = true;
                mainWindow.Close();
                return;
            }
            if (web != null && web.Settings)
                return;
            if (args.Key == Key.Tab)
            {
                bool moveIntoOverlay = sender == mainWindow || sourceBar.Visibility != Visibility.Visible;
                keyboardNavigation = true;
                ShowPlaybackControls();
                UpdateVolumeFlyout();
                if (moveIntoOverlay)
                {
                    bool reverse = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                    chrome.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                    {
                        if (!keyboardNavigation || !sourceBar.IsVisible)
                            return;
                        if (!overlay.Window.IsActive)
                            overlay.Window.Activate();
                        var target = reverse ? (fullscreenButton.IsEnabled ? fullscreenButton : moreButton) :
                            Find<Button>("ShowMembers");
                        Keyboard.Focus(target);
                    }));
                    args.Handled = true;
                }
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.None)
                return;
            if (args.Key == Key.Escape)
            {
                if (volumeFlyout.IsVisible)
                {
                    Keyboard.Focus(audioButton);
                    volumeFlyout.Visibility = Visibility.Collapsed;
                }
                else if (danmakuPanel.IsVisible)
                    CloseDanmaku(returnToMore: true);
                else if (sidebar.IsVisible || morePanel.IsVisible)
                {
                    DismissPanels();
                    Keyboard.Focus(chrome);
                    ShowPlaybackControls();
                }
                else if (windowChrome.Fullscreen)
                    SetFullscreen(false);
                else
                    return;
                args.Handled = true;
                return;
            }
            bool introKey = args.Key == Key.O || args.Key == Key.ImeProcessed && args.ImeProcessedKey == Key.O;
            if (introKey && !(Keyboard.FocusedElement is TextBoxBase))
            {
                args.Handled = true;
                if (!args.IsRepeat)
                    OnMediaInput("skipIntro");
                return;
            }
            if (args.OriginalSource != chrome && args.OriginalSource != videoArea && args.OriginalSource != mainWindow)
                return;
            string action;
            switch (args.Key)
            {
                case Key.Space: action = "playbackToggle"; break;
                case Key.Left: action = "seekBack"; break;
                case Key.Right: action = "seekForward"; break;
                default: return;
            }
            args.Handled = true;
            if (!args.IsRepeat)
                OnMediaInput(action);
        }

        private void OnMediaInput(string action)
        {
            if (web != null && web.Settings)
                return;
            ShowPlaybackControls();
            switch (action)
            {
                case "playbackToggle": TogglePlayback(); break;
                case "skipIntro":
                    if (CanOperate && state.SkipIntroSeconds > 0)
                        RequestRoomControl(PlaybackAction.SkipIntro, 0);
                    break;
                case "seekBack":
                case "seekForward":
                    if (CanOperate)
                        RequestRoomControl(PlaybackAction.SeekRelative, action == "seekBack" ? -5 : 5);
                    break;
                case "fullscreenToggle": SetFullscreen(!windowChrome.Fullscreen); break;
                case "fullscreenExit": SetFullscreen(false); break;
            }
        }

        private static ContextMenu NewMenu(Button anchor)
        {
            return new ContextMenu
            {
                PlacementTarget = anchor, Placement = PlacementMode.Top,
                Background = new SolidColorBrush(Color.FromRgb(25, 29, 32)), Foreground = anchor.Foreground
            };
        }

        private static MenuItem AddMenuItem(ContextMenu menu, string name, Action select)
        {
            var item = new MenuItem { Header = name, IsEnabled = select != null };
            if (select != null)
                item.Click += delegate { select(); };
            menu.Items.Add(item);
            return item;
        }

        private static string RateLabel(double rate)
        {
            return rate.ToString("0.##", CultureInfo.InvariantCulture) + "×";
        }

        private void EditSkipDuration()
        {
            if (state == null || holdingForSolo)
                return;
            var panel = new StackPanel { Margin = new Thickness(20), Resources = mainWindow.Resources };
            var access = canControl;
            var entry = new TextBox
            {
                Text = state.SkipIntroSeconds.ToString(CultureInfo.InvariantCulture), MaxLength = 4, IsReadOnly = !access
            };
            AutomationProperties.SetAutomationId(entry, "IntroDuration");
            AutomationProperties.SetName(entry, "跳片头时长（秒）");
            panel.Children.Add(new TextBlock
            {
                Text = "按 O 从当前进度跳片头。输入 0 可关闭快捷跳转。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
            });
            panel.Children.Add(new TextBlock { Text = (inRoom ? "全房跳片头时长" : "跳片头时长") + "（0–3600 秒）", Margin = new Thickness(0, 0, 0, 6) });
            panel.Children.Add(entry);
            var validation = new TextBlock
            {
                Text = access ? "" : "房主和授权成员可以修改。",
                Foreground = access ? Brushes.LightPink : mainWindow.Foreground, Margin = new Thickness(0, 6, 0, 8)
            };
            panel.Children.Add(validation);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var save = new Button { Content = "应用", IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            AutomationProperties.SetAutomationId(save, "SaveIntroDuration");
            if (access)
                buttons.Children.Add(save);
            buttons.Children.Add(new Button { Content = access ? "取消" : "关闭", IsCancel = true });
            panel.Children.Add(buttons);
            var dialog = new Window
            {
                Owner = mainWindow, Title = "观看设置", Width = 350, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false, Background = mainWindow.Background, Foreground = mainWindow.Foreground,
                FontFamily = mainWindow.FontFamily, FontSize = mainWindow.FontSize, Content = panel
            };
            int seconds = 0;
            save.Click += delegate
            {
                if (int.TryParse(entry.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds) &&
                    PlaybackState.IsValidSkipIntroSeconds(seconds))
                    dialog.DialogResult = true;
                else
                {
                    validation.Text = "请输入 0 至 3600 的整数。";
                    entry.Focus();
                    entry.SelectAll();
                }
            };
            dialog.SourceInitialized += delegate { WindowController.UseDarkTitleBar(new System.Windows.Interop.WindowInteropHelper(dialog).Handle); };
            dialog.Loaded += delegate { entry.Focus(); entry.SelectAll(); };
            if (dialog.ShowDialog() == true)
                RequestRoomControl(PlaybackAction.SetSkipIntroSeconds, seconds);
        }

        private void UpdateSharedControls()
        {
            rateButton.IsEnabled = state != null && !holdingForSolo && canControl;
            skipSettings.IsEnabled = state != null && !holdingForSolo;
            double rate = state == null ? 1 : state.Rate;
            string rateLabel = RateLabel(rate);
            if (!Equals(rateButton.Content, rateLabel))
            {
                rateButton.Content = rateLabel;
                AutomationProperties.SetName(rateButton, "播放倍速 " + rateLabel);
            }
            for (int i = 0; i < rateItems.Length; i++)
                rateItems[i].IsChecked = rate == PlaybackRates[i];
            var options = danmakuObserved.HasValue ? (danmakuObserved.Value ? "弹幕开" : "弹幕关") : "弹幕";
            if (!Equals(danmakuButton.Content, options))
                danmakuButton.Content = options;
            danmakuButton.Visibility = web != null ? Visibility.Visible : Visibility.Collapsed;
            bool media = source != null && source.IsAvailable && (web == null || !web.Settings);
            audioButton.IsEnabled = muteButton.IsEnabled = volume.IsEnabled = media;
            fullscreenButton.IsEnabled = media || windowChrome.Fullscreen;
            autoAdvance.IsEnabled = state != null && !holdingForSolo && canControl;
            bool advances = state != null && state.AutoAdvance;
            var autoIcon = advances ? AutoOn : AutoOff;
            if (autoAdvanceIcon.Data != autoIcon)
            {
                autoAdvanceIcon.Data = autoIcon;
                autoAdvanceIcon.Stroke = (Brush)mainWindow.FindResource(advances ? "CinemaAccent" : "Muted");
                string label = advances ? "自动连播 · 开" : "自动连播 · 关";
                autoAdvance.ToolTip = label;
                AutomationProperties.SetName(autoAdvance, label);
            }
            subtitles.IsEnabled = moreSubtitles.IsEnabled = media && (player != null || web != null);
            danmakuButton.IsEnabled = media;
        }

        private void UpdateAudioButton()
        {
            speakerIcon.Data = muted || volume.Value == 0 ? SilentSpeaker : Speaker;
            muteButton.Content = muted ? "恢复音量" : "静音";
            volumeLabel.Text = volume.Value.ToString("0", CultureInfo.InvariantCulture);
            AutomationProperties.SetName(audioButton, muted ? "本机音量 · 已静音" : "本机音量");
        }

        private void UpdateVolumeFlyout()
        {
            bool open = audioButton.IsEnabled && (volumeControl.IsMouseOver ||
                keyboardNavigation && volumeControl.IsKeyboardFocusWithin);
            volumeFlyout.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ApplyAudio()
        {
            if (player != null)
            {
                player.Volume = (int)Math.Round(volume.Value);
                player.Mute = muted || openDeadline != 0;
            }
            if (web != null)
            {
                web.SetMuted(muted || web.Settings || duration == 0);
                webSampleAfter = 0;
            }
        }

        private void SetFullscreen(bool enable)
        {
            if (windowChrome.Fullscreen == enable || enable && !fullscreenButton.IsEnabled)
                return;
            windowChrome.SetFullscreen(enable);
            DismissPanels();
            volumeFlyout.Visibility = Visibility.Collapsed;
            fullscreenIcon.Data = enable ? ShrinkIcon : ExpandIcon;
            AutomationProperties.SetName(fullscreenButton, enable ? "退出全屏" : "全屏");
            fullscreenButton.ToolTip = enable ? "退出全屏（Esc 或双击）" : "全屏（双击画面）";
            ShowPlaybackControls();
            chrome.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (!(overlay.Window.IsActive || mainWindow.IsActive))
                    return;
                overlay.Window.Activate();
                Keyboard.Focus(chrome);
            }));
        }

        private void ShowPlaybackControls()
        {
            if (web != null && web.Settings)
                return;
            lastActivity = PlaybackState.Now;
            sourceBar.Visibility = playbackBar.Visibility = Visibility.Visible;
        }

        private void UpdatePlaybackControls()
        {
            var now = PlaybackState.Now;
            if (roomFeedback.IsVisible && now >= feedbackUntil)
                roomFeedback.Visibility = Visibility.Collapsed;
            if (web != null && web.Settings)
                return;
            if (state == null || !state.Playing || duration == 0 || atEnd)
            {
                if (playbackBar.Visibility != Visibility.Visible)
                    ShowPlaybackControls();
                return;
            }
            if (now - lastActivity < 2 || dragging || sidebar.IsVisible || morePanel.IsVisible || danmakuPanel.IsVisible ||
                volumeFlyout.IsVisible ||
                rateButton.ContextMenu.IsOpen || subtitleMenu != null && subtitleMenu.IsOpen ||
                keyboardNavigation && chrome.IsKeyboardFocusWithin && !chrome.IsKeyboardFocused)
                return;
            if (sourceBar.Visibility == Visibility.Visible)
            {
                if (chrome.IsKeyboardFocusWithin)
                    Keyboard.Focus(chrome);
                sourceBar.Visibility = playbackBar.Visibility = Visibility.Collapsed;
            }
        }
    }
}
