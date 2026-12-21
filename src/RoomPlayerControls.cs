using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private const double ControlsIdleSeconds = 2.75;
        private const double ControlsTravel = 8;
        private static readonly Duration ControlsTransition = new Duration(TimeSpan.FromMilliseconds(50));
        private const string SpeakerBody = "M1,7 H5 L10,3 V17 L5,13 H1 Z ";
        private static readonly Geometry Speaker = Geometry.Parse(SpeakerBody + "M13,7 Q16,10 13,13 M16,4 Q22,10 16,16");
        private static readonly Geometry SilentSpeaker = Geometry.Parse(SpeakerBody + "M13,7 L19,13 M19,7 L13,13");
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
        private Button audioButton,
            danmakuButton, fullscreenButton, moreButton, returnFromWeb;
        private Path speakerIcon, playIcon, fullscreenIcon;
        private TextBlock volumeLabel;
        private Slider volume;
        private bool muted, surfaceClick;
        private bool controlsVisible = true;
        private int controlsTransition;
        private readonly TranslateTransform topControlsOffset = new TranslateTransform();
        private readonly TranslateTransform bottomControlsOffset = new TranslateTransform();
        private double lastActivity, feedbackUntil;
        private Point? lastPointer, surfacePress;
        private bool shortMouseCaptured;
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
            ViewerFocus.SetSurface(mainWindow, videoArea);
            ViewerFocus.SetSurface(overlay.Window, chrome);
            ViewerFocus.SetPlayerKeyHandler(mainWindow, OnPlayerKey);
            morePanel = Find<Border>("MorePanel");
            Chat = new RoomChatOverlay(chrome, overlay.Window, (Style)window.FindResource("CinemaButton"), morePanel);
            var chatButton = Find<Button>("OpenRoomChat");
            chatButton.Click += delegate
            {
                DismissPanels();
                Chat.OpenComposer();
            };
            Chat.RoomChanged += delegate
            {
                chatButton.Visibility = Chat.RoomVisit == Guid.Empty ? Visibility.Collapsed : Visibility.Visible;
            };
            windowChrome = new PlayerWindowChrome(window, overlay.Window, chrome);
            windowChrome.CaptionDragStarted += delegate { surfacePress = null; };
            sourceBar = Find<Grid>("SourceBar");
            sourceBar.RenderTransform = topControlsOffset;
            playbackBar.RenderTransform = bottomControlsOffset;
            sidebar = Find<Border>("MembersPanel");
            roomFeedback = Find<Border>("RoomFeedback");
            audioButton = Find<Button>("AudioOptions");
            speakerIcon = Find<Path>("SpeakerIcon");
            playIcon = Find<Path>("PlayIcon");
            fullscreenIcon = Find<Path>("FullscreenIcon");
            volume = Find<Slider>("AudioVolume");
            volumeControl = Find<Grid>("VolumeControl");
            volumeFlyout = Find<Border>("VolumeFlyout");
            volumeLabel = Find<TextBlock>("AudioVolumeLabel");
            danmakuButton = Find<Button>("Danmaku");
            fullscreenButton = Find<Button>("Fullscreen");
            moreButton = Find<Button>("ShowMore");
            returnFromWeb = Find<Button>("ReturnFromWeb");

            audioButton.Click += delegate
            {
                if (!volumeFlyout.IsVisible)
                {
                    if (!morePanel.IsVisible)
                        DismissPanels();
                    volumeFlyout.Visibility = Visibility.Visible;
                    UpdateAudioButton();
                    return;
                }
                ToggleMute();
            };
            InitializeSettings();
            InitializeShortcutReference();
            InitializePlaybackPresentation();
            foreach (var entry in new[] { "ShowMembers", "ShowEpisodes", "HomeWatchSolo", "HomeCreateRoom", "HomeJoinRoom" })
                Find<Button>(entry).Click += delegate { CloseWorkSocial(); CloseVolumeFlyout(); CloseMore(); CloseDanmaku(); CloseViewingFlyout(); };
            volume.PreviewMouseLeftButtonDown += BeginVolumeDrag;
            volume.PreviewMouseMove += MoveVolumeDrag;
            volume.PreviewMouseLeftButtonUp += EndVolumeDrag;
            volume.ValueChanged += delegate { ApplyAudio(); UpdateAudioButton(); };
            InitializeDanmakuPanel();
            danmakuButton.Click += delegate { OpenDanmaku(); };
            fullscreenButton.Click += delegate { SetFullscreen(!windowChrome.Fullscreen); };
            fullscreenIcon.Data = ExpandIcon;
            mainWindow.PreviewKeyDown += OnPlayerKey;
            overlay.Window.PreviewKeyDown += OnPlayerKey;
            overlay.Window.Deactivated += delegate { CloseVolumeFlyout(); };
            chrome.QueryCursor += delegate(object sender, QueryCursorEventArgs args)
            {
                if (args.OriginalSource == chrome)
                {
                    args.Cursor = controlsVisible ? Cursors.Arrow : Cursors.None;
                    args.Handled = true;
                }
            };
            chrome.PreviewMouseMove += delegate(object sender, MouseEventArgs args)
            {
                OnPointerActivity();
                if (!shortMouseCaptured || !surfacePress.HasValue || args.LeftButton != MouseButtonState.Pressed)
                    return;
                var movement = args.GetPosition(chrome) - surfacePress.Value;
                if (shortDrag || Math.Abs(movement.Y) > Math.Max(8, Math.Abs(movement.X)))
                    MoveShortDrag(movement.Y);
            };
            chrome.LostMouseCapture += delegate
            {
                if (!shortMouseCaptured)
                    return;
                shortMouseCaptured = false;
                surfacePress = null;
                ReleaseShortDrag();
            };
            chrome.PreviewMouseDown += delegate(object sender, MouseButtonEventArgs args)
            {
                bool doubleClick = args.ChangedButton == MouseButton.Left && args.ClickCount == 2 && surfaceClick &&
                    !Chat.IsFromChat(args.OriginalSource as DependencyObject);
                surfaceClick = false;
                if (doubleClick)
                {
                    // A first click can reveal a control under the second click's position.
                    SetFullscreen(!windowChrome.Fullscreen);
                    args.Handled = true;
                    return;
                }
                var pointerTarget = args.OriginalSource as Visual;
                if (morePanel.IsVisible && settingsFrom == subtitles && !ViewerFocus.Within(pointerTarget, morePanel) &&
                    !ViewerFocus.Within(pointerTarget, volumeControl))
                {
                    CloseMore();
                    if (args.OriginalSource == chrome && args.ChangedButton == MouseButton.Left)
                    {
                        args.Handled = true;
                        return;
                    }
                }
                if (volumeFlyout.IsVisible && (pointerTarget == null ||
                    pointerTarget != volumeControl && !volumeControl.IsAncestorOf(pointerTarget)))
                {
                    CloseVolumeFlyout();
                    if (args.OriginalSource == chrome && args.ChangedButton == MouseButton.Left)
                    {
                        chrome.Focus();
                        surfaceClick = true;
                        ShowPlaybackControls();
                        args.Handled = true;
                        return;
                    }
                }
                if (args.OriginalSource != chrome || args.ChangedButton != MouseButton.Left)
                    ShowPlaybackControls();
            };
            chrome.MouseLeftButtonDown += OnSurfaceDown;
            chrome.MouseLeftButtonUp += OnSurfaceUp;
            InitializeGuide();
            UpdateAudioButton();
        }

        public void ShowCinema()
        {
            overlay.SetEnabled(true);
            ShowPlaybackControls();
            timer.Start();
        }

        public void RefreshCinemaControls()
        {
            ShowPlaybackControls();
        }

        public void ShowRoomFeedback(string text, Brush foreground)
        {
            var label = Find<TextBlock>("RoomFeedbackText");
            label.Foreground = foreground;
            label.Text = text;
            feedbackUntil = PlaybackState.Now + 4;
            roomFeedback.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void DismissPanels(bool keepEpisodes = false)
        {
            CloseSocialExtras();
            CancelSocialFollow();
            CloseWorkSocial();
            CloseViewingFlyout();
            CloseVolumeFlyout();
            if (!keepEpisodes || Find<Grid>("EpisodePane").Visibility != Visibility.Visible)
                sidebar.Visibility = Visibility.Collapsed;
            CloseMore();
            CloseDanmaku();
            CloseBiliQualityMenu();
        }

        private void SetOfficialPage(bool open)
        {
            DismissPanels();
            Chat.SetVideoActive(!open);
            SetControlsVisible(true, animate: false);
            chrome.Background = open ? Brushes.Transparent : SurfaceInput;
            windowChrome.SetOverlayClickThrough(open);
            sourceBar.Visibility = Visibility.Visible;
            UpdateSourceTitleVisibility(open);
            playbackBar.Visibility =
                Find<StackPanel>("RoomEpisodeCommands").Visibility = Find<Border>("WindowCommandDivider").Visibility =
                open ? Visibility.Collapsed : Visibility.Visible;
            returnFromWeb.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (!open)
                ShowPlaybackControls();
        }

        private void OnPointerActivity()
        {
            var position = CursorPosition();
            if (lastPointer == position)
                return;
            lastPointer = position;
            if (web != null && web.Settings)
                return;
            ShowPlaybackControls();
        }

        private void OnSurfaceDown(object sender, MouseButtonEventArgs args)
        {
            surfacePress = null;
            if ((IsShortVideo ? !IsShortGestureTarget(args.OriginalSource as DependencyObject) : args.OriginalSource != chrome) ||
                web != null && web.Settings)
                return;
            chrome.Focus();
            surfacePress = args.GetPosition(chrome);
            if (IsShortVideo && !IsCaptionPoint(surfacePress.Value) && CanSwipeSurface())
            {
                shortGestureSelection = state.Viewing.Short.Selection;
                shortMouseCaptured = chrome.CaptureMouse();
            }
            else
                windowChrome.BeginCaptionDrag(args);
            args.Handled = true;
        }

        private bool IsCaptionPoint(Point point)
        {
            return !windowChrome.Fullscreen && point.Y >= 0 && point.Y < 54;
        }

        private void OnSurfaceUp(object sender, MouseButtonEventArgs args)
        {
            var start = surfacePress;
            surfacePress = null;
            bool captured = shortMouseCaptured;
            shortMouseCaptured = false;
            if (captured)
                chrome.ReleaseMouseCapture();
            if (!start.HasValue ||
                (IsShortVideo ? !IsShortGestureTarget(args.OriginalSource as DependencyObject) : args.OriginalSource != chrome))
                return;
            var end = args.GetPosition(chrome);
            if (captured && IsCurrentShortGesture() && CanSwipeSurface() && IsVerticalSwipe(start.Value, end))
            {
                InvokeShortSwipe(end.Y < start.Value.Y);
                ReleaseShortDrag();
                args.Handled = true;
                return;
            }
            bool draggedShort = shortDrag;
            ReleaseShortDrag();
            if (!draggedShort && Math.Abs(end.X - start.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(end.Y - start.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                surfaceClick = true;
                TogglePlaybackControls();
            }
            args.Handled = true;
        }

        private static Point CursorPosition()
        {
            NativeCursor cursor;
            GetCursorPos(out cursor);
            return new Point(cursor.X, cursor.Y);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeCursor { public int X, Y; }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativeCursor cursor);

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
            lastActivity = PlaybackState.Now;
            if (listeningSlot != null)
            {
                CaptureShortcut(args);
                return;
            }
            if (Chat.HandleComposerKey(args))
            {
                args.Handled = true;
                return;
            }
            if (Chat.HasFocus || ViewerFocus.IsEditor(args.OriginalSource as DependencyObject))
                return;
            // Native browser input is dispatched by the page after it has checked DOM focus.
            if (Keyboard.FocusedElement is Microsoft.Web.WebView2.Wpf.IWebView2 ||
                args.OriginalSource is Microsoft.Web.WebView2.Wpf.IWebView2)
                return;
            if (Keyboard.Modifiers != ModifierKeys.None)
                return;
            if (SocialFollowConfirmationOpen && args.Key == Key.Enter)
            {
                CancelSocialFollow();
                args.Handled = true;
                return;
            }
            if (args.Key == Key.Escape)
            {
                args.Handled = args.IsRepeat || EscapePlaybackSurface();
                return;
            }
            args.Handled = TryOpenShortcutReference(args.Key, args.IsRepeat) || InvokeShortcut(args.Key, args.IsRepeat);
        }

        private bool EscapePlaybackSurface()
        {
            if (ShortcutMenuOpen)
                shortcutMenu.IsOpen = false;
            else if (SocialFollowConfirmationOpen)
                CancelSocialFollow();
            else if (SocialExtrasOpen)
                CloseSocialExtras();
            else if (WorkSocialOpen)
                CloseWorkSocial(restoreFocus: true);
            else if (volumeFlyout.IsVisible)
                CloseVolumeFlyout();
            else if (ViewingFlyout.IsVisible)
                CloseViewingFlyout();
            else if (danmakuPanel.IsVisible)
                CloseDanmaku(returnToMore: true);
            else if (morePanel.IsVisible)
                BackOrCloseSettings();
            else if (sidebar.IsVisible)
            {
                DismissPanels();
                ShowPlaybackControls();
            }
            else if (windowChrome.Fullscreen)
                SetFullscreen(false);
            else
                return DismissActiveGuide();
            return true;
        }

        private void OnMediaInput(string action)
        {
            if (action.StartsWith(DraftMessage, StringComparison.Ordinal))
            {
                ReadSocialDraftMessage(action.Substring(DraftMessage.Length));
                return;
            }
            if (action == "socialLogin")
            {
                ShowSocialLoginRequired();
                return;
            }
            if (action == "socialDraftUnavailable")
            {
                ShowSocialFeedback("此回复框暂无法确认回复对象，草稿暂不可用。");
                return;
            }
            if (action == "closeWorkSocial")
            {
                CloseWorkSocial(restoreFocus: true);
                return;
            }
            if (WorkSocialOpen && action != "pointerMove")
                return;
            if (web != null && web.Settings)
                return;
            if (action == "pointerMove")
            {
                OnPointerActivity();
                return;
            }
            if (action == "videoClick")
            {
                Chat.HideFaces();
                TogglePlaybackControls();
                return;
            }
            ShowPlaybackControls();
            switch (action)
            {
                case "fullscreenToggle": SetFullscreen(!windowChrome.Fullscreen); break;
                case "fullscreenExit": SetFullscreen(false); break;
            }
        }

        private ContextMenu NewMenu(Button anchor)
        {
            var menu = new ContextMenu
            {
                PlacementTarget = anchor, Placement = PlacementMode.Top
            };
            TrackShortcutMenu(menu);
            return menu;
        }

        private static MenuItem AddMenuItem(ContextMenu menu, string name, Action select)
        {
            var item = new MenuItem { Header = name, IsEnabled = select != null };
            if (select != null)
                item.Click += delegate { select(); };
            menu.Items.Add(item);
            return item;
        }

        private void UpdateSharedControls()
        {
            bool media = source != null && source.IsAvailable;
            bool playableSurface = media || douyin != null && duration > 0;
            if (!playableSurface)
                CloseVolumeFlyout();
            audioButton.IsEnabled = volume.IsEnabled = playableSurface;
            fullscreenButton.IsEnabled = playableSurface || windowChrome.Fullscreen;
            danmakuButton.IsEnabled = media && web != null;
            audioButton.Visibility = audioButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            fullscreenButton.Visibility = fullscreenButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            UpdateSettings(media);
            UpdateWindowFit();
            UpdateBiliQualityControl();
        }

        private void UpdateAudioButton()
        {
            speakerIcon.Data = muted || volume.Value == 0 ? SilentSpeaker : Speaker;
            volumeLabel.Text = volume.Value.ToString("0", CultureInfo.InvariantCulture);
            string label = muted ? "本机音量 · 已静音" : "本机音量";
            string next = volumeFlyout.Visibility == Visibility.Visible ? (muted ? "再点恢复" : "再点静音") : "展开音量";
            audioButton.ToolTip = next + "\n" + Hint(PlayerShortcut.Mute, "静音切换") + "\n" +
                Hint(PlayerShortcut.VolumeDown, "降低音量") + "\n" + Hint(PlayerShortcut.VolumeUp, "提高音量");
            AutomationProperties.SetName(audioButton, label + " · " + next);
        }

        private void ToggleMute()
        {
            muted = !muted;
            ApplyAudio();
            UpdateAudioButton();
        }

        private void CloseVolumeFlyout()
        {
            if (volume.IsMouseCaptured)
                volume.ReleaseMouseCapture();
            if (volumeFlyout.Visibility == Visibility.Visible)
            {
                volumeFlyout.Visibility = Visibility.Collapsed;
                UpdateAudioButton();
            }
        }

        private void BeginVolumeDrag(object sender, MouseButtonEventArgs args)
        {
            if (!volume.CaptureMouse())
                return;
            SetVolumeFromPointer(args);
            args.Handled = true;
        }

        private void MoveVolumeDrag(object sender, MouseEventArgs args)
        {
            if (!volume.IsMouseCaptured || args.LeftButton != MouseButtonState.Pressed)
                return;
            SetVolumeFromPointer(args);
            args.Handled = true;
        }

        private void SetVolumeFromPointer(MouseEventArgs args)
        {
            var track = (Track)volume.Template.FindName("PART_Track", volume);
            if (track != null)
                SetVolumeFromTrack(track, args.GetPosition(track).Y);
        }

        private void SetVolumeFromTrack(Track track, double pointerY)
        {
            double thumbHeight = track.Thumb.ActualHeight;
            double travel = track.ActualHeight - thumbHeight;
            if (travel <= 0)
                return;
            // Keep consecutive moves independent of the thumb's latest layout position.
            double fraction = (track.ActualHeight - pointerY - thumbHeight / 2) / travel;
            double level = Math.Max(0, Math.Min(1, fraction));
            volume.Value = Math.Round(volume.Minimum + level * (volume.Maximum - volume.Minimum));
        }

        private void EndVolumeDrag(object sender, MouseButtonEventArgs args)
        {
            if (!volume.IsMouseCaptured)
                return;
            volume.ReleaseMouseCapture();
            args.Handled = true;
        }

        private void ApplyAudio()
        {
            if (player != null)
            {
                player.Volume = (int)Math.Round(volume.Value);
                player.Mute = muted || openDeadline != 0;
            }
            if (web != null)
                web.SetMuted(muted || web.Settings || duration == 0 || IsShortVideo && !shortForegroundPresented);
            if (web != null || douyin != null)
                webSampleAfter = 0;
        }

        private void SetFullscreen(bool enable)
        {
            if (windowChrome.Fullscreen == enable || enable && !fullscreenButton.IsEnabled)
                return;
            if (EpisodeFullscreenChanging != null)
                EpisodeFullscreenChanging(enable);
            windowChrome.SetFullscreen(enable);
            DismissPanels(keepEpisodes: true);
            UpdateWindowFit();
            fullscreenIcon.Data = enable ? ShrinkIcon : ExpandIcon;
            AutomationProperties.SetName(fullscreenButton, enable ? "退出全屏" : "全屏");
            UpdateFullscreenHint();
            ShowPlaybackControls();
            chrome.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (!(overlay.Window.IsActive || mainWindow.IsActive))
                    return;
                overlay.Window.Activate();
                if (!Chat.HasFocus)
                    Keyboard.Focus(chrome);
            }));
        }

        private void ShowPlaybackControls()
        {
            if (web != null && web.Settings)
                return;
            lastActivity = PlaybackState.Now;
            SetControlsVisible(true);
        }

        private void TogglePlaybackControls()
        {
            if (duration <= 0 || cover.IsVisible)
                return;
            if (!controlsVisible)
                ShowPlaybackControls();
            else
            {
                DismissPanels();
                HidePlaybackControls();
            }
        }

        private void HidePlaybackControls()
        {
            // WPF can raise a move when focus or the element underneath a stationary cursor changes.
            lastPointer = CursorPosition();
            SetControlsVisible(false);
        }

        private void SetControlsVisible(bool visible, bool animate = true)
        {
            if (controlsVisible == visible && animate)
                return;
            controlsVisible = visible;
            if (!visible)
                HideGuide();
            int transition = ++controlsTransition;
            if (visible)
                sourceBar.Visibility = playbackBar.Visibility = Visibility.Visible;
            sourceBar.IsHitTestVisible = playbackBar.IsHitTestVisible = visible;
            UpdateSocialRailVisibility(animate);
            MoveControlBar(sourceBar, topControlsOffset, TranslateTransform.YProperty, -ControlsTravel, visible, animate);
            MoveControlBar(playbackBar, bottomControlsOffset, TranslateTransform.YProperty, ControlsTravel, visible, animate, () =>
            {
                if (transition == controlsTransition && !controlsVisible)
                    sourceBar.Visibility = playbackBar.Visibility = Visibility.Collapsed;
            });
            if (chrome.IsMouseOver)
                Mouse.UpdateCursor();
        }

        private static void MoveControlBar(FrameworkElement bar, TranslateTransform offset, DependencyProperty axis, double hiddenOffset,
            bool visible, bool animate, Action completed = null)
        {
            double fromOpacity = bar.Opacity;
            double fromOffset = (double)offset.GetValue(axis);
            double toOpacity = visible ? 1 : 0;
            double toOffset = visible ? 0 : hiddenOffset;
            bar.Opacity = toOpacity;
            offset.SetValue(axis, toOffset);
            if (!animate)
            {
                bar.BeginAnimation(UIElement.OpacityProperty, null);
                offset.BeginAnimation(axis, null);
                return;
            }
            var fade = new DoubleAnimation(fromOpacity, toOpacity, ControlsTransition) { FillBehavior = FillBehavior.Stop };
            if (completed != null)
                fade.Completed += delegate { completed(); };
            bar.BeginAnimation(UIElement.OpacityProperty, fade);
            offset.BeginAnimation(axis,
                new DoubleAnimation(fromOffset, toOffset, ControlsTransition) { FillBehavior = FillBehavior.Stop });
        }

        private void UpdatePlaybackControls()
        {
            var now = PlaybackState.Now;
            if (roomFeedback.IsVisible && now >= feedbackUntil)
                roomFeedback.Visibility = Visibility.Collapsed;
            RefreshGuide();
            UpdateShortcutReference();
            if (web != null && web.Settings)
                return;
            if (duration == 0 || cover.IsVisible)
            {
                if (!controlsVisible)
                    ShowPlaybackControls();
                return;
            }
            if (dragging || Mouse.Captured != null && chrome.IsMouseCaptureWithin || sourceBar.IsMouseOver ||
                playbackBar.IsMouseOver || sidebar.IsVisible || morePanel.IsVisible || danmakuPanel.IsVisible || volumeFlyout.IsVisible ||
                ViewingFlyout.IsVisible || ShortRailActive || socialRailShown && socialRail.IsMouseOver ||
                Find<FrameworkElement>("AccountsLoginMark").Visibility == Visibility.Visible ||
                biliQualityMenu != null && biliQualityMenu.IsOpen)
            {
                lastActivity = now;
                return;
            }
            if (controlsVisible && now - lastActivity >= ControlsIdleSeconds)
                HidePlaybackControls();
        }
    }
}
