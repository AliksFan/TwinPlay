using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private DouyinPlayer douyin;
        private DouyinWork douyinWork;
        private DouyinPlayer douyinSampling;
        private Window interactionWindow;
        private Point? shortTouchStart;
        private int shortTouchId;
        private long douyinRetriedSelection = -1;
        public event Action ShortSwipe;

        private bool IsShortVideo
        {
            get { return state != null && state.Viewing != null && state.Viewing.Mode == RoomMode.ShortVideo; }
        }

        private void AttachShortPlayerControls()
        {
            var interactions = Find<Button>("PlatformInteractions");
            interactions.Click += delegate { OpenPlatformInteractions(interactions); };
            var more = Find<Button>("ShortMoreInteractions");
            more.Click += delegate { OpenPlatformInteractions(more); };
            AttachWorkSocialControls();
            Find<Button>("RetryShortWork").Click += delegate { ReopenCurrentShort(); };
            chrome.PreviewMouseWheel += delegate(object sender, MouseWheelEventArgs args)
            {
                if (args.Delta < 0 && args.OriginalSource == chrome && CanSwipeSurface())
                {
                    args.Handled = true;
                    InvokeShortSwipe();
                }
            };
            chrome.PreviewTouchDown += delegate(object sender, TouchEventArgs args)
            {
                shortTouchStart = args.OriginalSource == chrome && CanSwipeSurface() ? args.GetTouchPoint(chrome).Position : (Point?)null;
                shortTouchId = args.TouchDevice.Id;
            };
            chrome.PreviewTouchUp += delegate(object sender, TouchEventArgs args)
            {
                if (shortTouchId != args.TouchDevice.Id)
                    return;
                var start = shortTouchStart;
                shortTouchStart = null;
                if (start.HasValue && CanSwipeSurface() && IsUpwardSwipe(start.Value, args.GetTouchPoint(chrome).Position))
                {
                    args.Handled = true;
                    surfacePress = null;
                    InvokeShortSwipe();
                }
            };
        }

        private bool CanSwipeSurface()
        {
            return IsShortVideo && canControl && !sidebar.IsVisible && !morePanel.IsVisible &&
                !danmakuPanel.IsVisible && !ViewingFlyout.IsVisible && !WorkSocialOpen && !Chat.HasFocus && (web == null || !web.Settings);
        }

        private static bool IsUpwardSwipe(Point start, Point end)
        {
            double height = start.Y - end.Y;
            return height > 56 && Math.Abs(end.X - start.X) < height;
        }

        private void InvokeShortSwipe()
        {
            var swipe = ShortSwipe;
            if (swipe != null)
                swipe();
        }

        private async void OpenDouyin(DouyinWork work, ShortPreload prepared = null)
        {
            var openingGeneration = mediaGeneration + 1;
            CloseMedia();
            if (mediaGeneration != openingGeneration)
            {
                if (prepared != null)
                    ReleaseShortPreload(prepared);
                return;
            }
            douyinWork = work;
            var opened = prepared == null ? new DouyinPlayer() : prepared.Douyin;
            douyin = opened;
            opened.MediaInput += OnMediaInput;
            if (prepared == null)
                surface.Children.Add(opened.View);
            SetMediaName("抖音 · " + work.Id);
            webOpening = PlaybackState.Now;
            TrackShortOpening(prepared);
            ShowMessage("正在打开抖音作品…");
            UpdateControls();
            if (douyin != opened)
                return;
            if (prepared == null)
                await opened.OpenAsync(work);
            else
            {
                if (shortOpeningPath == ShortOpeningPath.Warm)
                    opened.ResumePreparedPlayback();
                UpdateDouyin();
            }
        }

        private void ReopenCurrentShort()
        {
            var work = IsShortVideo ? state.Viewing.Short.Work : null;
            if (work == null)
                return;
            if (work.Platform == ShortPlatform.Douyin)
            {
                DouyinWork requested;
                if (DouyinWork.TryParse(work.DouyinId, out requested))
                    OpenDouyin(requested);
            }
            else if (source != null && source.IsWeb)
                OpenWeb(source);
        }

        private bool TryReopenDouyin(DouyinPlayer failed)
        {
            var current = IsShortVideo ? state.Viewing.Short : null;
            if (douyin != failed || current == null || current.Work == null || douyinWork == null ||
                current.Work.DouyinId != douyinWork.Id || current.Selection == douyinRetriedSelection)
                return false;
            douyinRetriedSelection = current.Selection;
            RoomLog.Write("DOUYIN_PLAYER_REOPEN id=" + douyinWork.Id + " selection=" + current.Selection);
            ReopenCurrentShort();
            return true;
        }

        private async void UpdateDouyin()
        {
            var opened = douyin;
            if (opened == null || state == null || holdingForSolo)
                return;
            if (ShouldRetryShortCold(opened.Error != null))
            {
                RoomLog.Write("SHORT_PRELOAD_REOPEN url=" + openingShortUrl);
                OpenDouyin(douyinWork);
                return;
            }
            if (opened.Error != null)
            {
                if (TryReopenDouyin(opened))
                    return;
                if (opened.View.Visibility != Visibility.Hidden)
                {
                    RoomLog.Write("DOUYIN_PLAYER_ERROR id=" + douyinWork.Id + " " + opened.Error);
                    duration = 0;
                    opened.View.Visibility = Visibility.Hidden;
                    ShowMessage(opened.Error, offerSelection: true);
                    UpdateControls();
                }
                return;
            }
            var now = PlaybackState.Now;
            if (ShortHandoffPending || douyinSampling == opened || now < webSampleAfter)
                return;
            var room = state;
            long serial = webSerial;
            double target = Math.Max(0, room.PositionAt(now));
            douyinSampling = opened;
            webSampleAfter = now + .18;
            DouyinPlaybackSample sample;
            try
            {
                sample = await opened.StepAsync(target, room.Playing, serial, room.Rate, volume.Value / 100,
                    muted || !shortForegroundRevealed, measurePresentation: shortForegroundRevealed);
            }
            finally { if (douyinSampling == opened) douyinSampling = null; }
            if (douyin != opened || serial != webSerial || holdingForSolo)
                return;
            if (sample != null && sample.Mismatch)
            {
                if (ShouldRetryShortCold(true))
                {
                    RoomLog.Write("SHORT_PRELOAD_REOPEN url=" + openingShortUrl);
                    OpenDouyin(douyinWork);
                    return;
                }
                if (TryReopenDouyin(opened))
                    return;
                duration = 0;
                opened.View.Visibility = Visibility.Hidden;
                ShowMessage("抖音页面没有打开房间指定的作品。", offerSelection: true);
                UpdateControls();
                return;
            }
            if (sample == null || !sample.Ready || sample.WorkId != douyinWork.Id)
            {
                if (duration == 0 && now - webOpening > 25 && message.Text != "抖音作品尚未就绪。")
                    ShowMessage("抖音作品尚未就绪。", offerSelection: true);
                return;
            }
            bool opening = duration == 0;
            if (!sample.Seeking)
                ObserveShortForeground(opened.View, sample.Frames, sample.Presented);
            if (opening)
            {
                HideMessage();
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "DOUYIN_PLAYER_OPENED id={0} episodeRun={1} frame={2}x{3} frames={4} duration={5:F3}",
                    douyinWork.Id, room.EpisodeRun, sample.Width, sample.Height, sample.Frames, sample.Duration));
            }
            if (sample.Duration != duration)
            {
                duration = sample.Duration;
                updatingSlider = true;
                slider.Maximum = duration;
                updatingSlider = false;
            }
            if (!sample.Seeking && (webApplied != serial || appliedRate != sample.Rate) &&
                Math.Abs(Math.Min(duration, target) - sample.Position) < .95 && (sample.Ended || sample.Paused != room.Playing))
            {
                webApplied = serial;
                appliedRate = sample.Rate;
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "DOUYIN_PLAYER_APPLIED id={0} timeline={1} target={2:F3} actual={3:F3} playing={4} frames={5}",
                    douyinWork.Id, room.Timeline, target, sample.Position, !sample.Paused, sample.Frames));
            }
            atEnd = sample.Ended;
            webPosition = sample.Position;
            ShowPosition(atEnd ? duration : sample.Position);
            if (sample.Ended && room.Playing && target >= duration - .85 && webEndedTimeline != room.Timeline)
            {
                webEndedTimeline = room.Timeline;
                RoomLog.Write("PLAYER_VIDEO_ENDED DOUYIN " + room);
                reportVideoEnd(room.Timeline);
            }
            UpdateControls();
        }

        private bool ShortRailActive
        {
            get
            {
                var rail = Find<Border>("ShortInteractions");
                return WorkSocialOpen || rail.IsVisible && (rail.IsMouseOver || rail.IsKeyboardFocusWithin) ||
                    biliInteractionMenu != null && biliInteractionMenu.IsOpen;
            }
        }

        private void UpdatePlatformInteractionButton()
        {
            bool available = WorkSocialAvailable;
            Find<Button>("PlatformInteractions").Visibility = available && !IsShortVideo ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("ShortMoreInteractions").Visibility = IsShortVideo ? Visibility.Visible : Visibility.Collapsed;
            Find<Border>("ShortInteractions").Visibility = available && controlsVisible ? Visibility.Visible : Visibility.Collapsed;
            Find<Border>("SourceTitle").Visibility = !IsShortVideo && name.Text.Length > 0 && (web == null || !web.Settings)
                ? Visibility.Visible : Visibility.Collapsed;
            UpdateWorkSocial();
        }

        private void ClosePlatformEffects()
        {
            ResetWorkSocial();
            if (interactionWindow != null)
                interactionWindow.Close();
            CloseBiliInteractionMenu();
            var closed = douyin;
            douyin = null;
            douyinWork = null;
            if (closed != null)
            {
                surface.Children.Remove(closed.View);
                closed.Dispose();
            }
        }

        private ContextMenu biliInteractionMenu;

        private void CloseBiliInteractionMenu()
        {
            if (biliInteractionMenu != null)
                biliInteractionMenu.IsOpen = false;
        }

        private async void OpenPlatformInteractions(Button button)
        {
            if (douyin != null && duration > 0)
            {
                OpenDouyinMenu(button, douyinWork);
                return;
            }
            var browser = web;
            var selected = source;
            if (browser == null || browser.Settings || selected == null || duration <= 0)
                return;
            CloseBiliInteractionMenu();
            DismissPanels();
            var menu = NewMenu(button);
            menu.Placement = IsShortVideo ? System.Windows.Controls.Primitives.PlacementMode.Left :
                System.Windows.Controls.Primitives.PlacementMode.Bottom;
            AutomationProperties.SetName(menu, "B 站作品互动");
            biliInteractionMenu = menu;
            menu.Items.Add(new MenuItem { Header = "正在读取当前作品的互动…", IsEnabled = false });
            menu.Closed += delegate { if (biliInteractionMenu == menu) biliInteractionMenu = null; };
            menu.IsOpen = true;
            var details = await browser.ReadInteractionsAsync();
            if (!menu.IsOpen || browser != web || !ReferenceEquals(source, selected))
                return;
            menu.Items.Clear();
            if (details == null)
            {
                menu.Items.Add(new MenuItem { Header = "当前作品的互动暂不可用", IsEnabled = false });
                if (IsShortVideo)
                    AddBiliWorkLink(menu, selected.Url, () => web == browser && ReferenceEquals(source, selected));
                return;
            }
            EpisodeSource officialSource;
            if (!EpisodeSource.TryBilibili(details.ShareUrl, out officialSource))
                return;
            Func<bool> stillPlaying = () => web == browser && ReferenceEquals(source, selected);
            if (details.Danmaku)
                AddMenuItem(menu, "弹幕", () => { menu.IsOpen = false; if (stillPlaying()) OpenDanmaku(); });
            AddBiliAction(menu, details.Coin, "投币", officialSource, BilibiliInteractionAction.Coin, stillPlaying);
            AddBiliAction(menu, details.Follow, "关注", officialSource, BilibiliInteractionAction.Follow, stillPlaying);
            AddBiliWorkLink(menu, details.ShareUrl, stillPlaying);
            RoomLog.Write("BILI_PLAYER_INTERACTIONS url=" + details.ShareUrl + " comments=" + details.Comments +
                " danmaku=" + details.Danmaku + " like=" + details.Like + " favorite=" + details.Favorite +
                " coin=" + details.Coin + " follow=" + details.Follow);
        }

        private void AddBiliWorkLink(ContextMenu menu, string url, Func<bool> stillPlaying)
        {
            var command = AddMenuItem(menu, "复制作品链接", () =>
            {
                menu.IsOpen = false;
                if (stillPlaying())
                    CopyCurrentWork(url);
            });
            AutomationProperties.SetAutomationId(command, "ShortInteractionCopy");
        }

        private void AddBiliAction(ContextMenu menu, bool enabled, string label, EpisodeSource officialSource,
            BilibiliInteractionAction action, Func<bool> stillPlaying)
        {
            if (!enabled)
                return;
            var command = AddMenuItem(menu, label, delegate
            {
                menu.IsOpen = false;
                if (!stillPlaying())
                    return;
                OpenOfficialBiliInteraction(officialSource, action);
            });
            AutomationProperties.SetAutomationId(command, "ShortInteraction" + action);
        }

        private void OpenOfficialBiliInteraction(EpisodeSource officialSource, BilibiliInteractionAction action)
        {
            if (interactionWindow != null)
                interactionWindow.Close();
            var opened = BilibiliInteractionWindow.Show(mainWindow, officialSource, action);
            if (opened != null)
                TrackInteractionWindow(opened);
        }

        private void OpenDouyinMenu(Button anchor, DouyinWork work)
        {
            if (work == null)
                return;
            CloseBiliInteractionMenu();
            DismissPanels();
            var menu = NewMenu(anchor);
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Left;
            AutomationProperties.SetName(menu, "抖音作品互动");
            biliInteractionMenu = menu;
            AddMenuItem(menu, "弹幕", () => { if (douyinWork == work) OpenDouyinInteractions(work, "Danmaku"); });
            AutomationProperties.SetAutomationId(
                AddMenuItem(menu, "关注", () => { if (douyinWork == work) OpenDouyinInteractions(work, "Follow"); }),
                "ShortInteractionFollow");
            AutomationProperties.SetAutomationId(
                AddMenuItem(menu, "复制作品链接", () => { if (douyinWork == work) CopyCurrentWork(work.Url); }),
                "ShortInteractionCopy");
            menu.Closed += delegate { if (biliInteractionMenu == menu) biliInteractionMenu = null; };
            menu.IsOpen = true;
        }

        private void CopyCurrentWork(string url)
        {
            try { Clipboard.SetText(url); ShowRoomFeedback("已复制作品链接。", (System.Windows.Media.Brush)mainWindow.FindResource("Muted")); }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                ShowRoomFeedback("暂时无法复制作品链接。", (System.Windows.Media.Brush)mainWindow.FindResource("EpisodeError"));
            }
        }

        private void TrackInteractionWindow(Window opened)
        {
            interactionWindow = opened;
            bool restorePlaybackFocus = false;
            opened.Closing += delegate { restorePlaybackFocus = opened.IsActive; };
            opened.Closed += delegate
            {
                if (interactionWindow == opened)
                {
                    interactionWindow = null;
                    ShowPlaybackControls();
                    if (restorePlaybackFocus)
                        chrome.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
                        {
                            if (interactionWindow != null || !mainWindow.IsActive || Chat.HasFocus || ShortcutPanelsOpen ||
                                web != null && web.Settings)
                                return;
                            overlay.Window.Activate();
                            Keyboard.Focus(chrome);
                        }));
                }
            };
        }

        private void OpenDouyinInteractions(DouyinWork work, string action)
        {
            if (interactionWindow != null)
            {
                interactionWindow.Close();
            }
            DismissPanels();
            var interactions = new DouyinInteractions();
            var panel = new DockPanel { Resources = mainWindow.Resources };
            var top = new DockPanel { Margin = new Thickness(12, 4, 12, 4) };
            var copy = new Button { Content = "复制作品链接", Style = (Style)mainWindow.FindResource("PlayerButton") };
            var comments = new Button { Content = "查看评论", Style = copy.Style, IsEnabled = false };
            var close = new Button { Content = "关闭", Style = copy.Style };
            AutomationProperties.SetAutomationId(close, "CloseDouyinInteractions");
            copy.Click += delegate { if (douyinWork == work) CopyCurrentWork(work.Url); };
            DockPanel.SetDock(close, Dock.Right);
            DockPanel.SetDock(copy, Dock.Right);
            top.Children.Add(close);
            top.Children.Add(copy);
            var info = new TextBlock { Text = "正在打开抖音作品 " + work.Id + "…", VerticalAlignment = VerticalAlignment.Center };
            top.Children.Add(info);
            DockPanel.SetDock(top, Dock.Top);
            panel.Children.Add(top);
            panel.Children.Add(interactions.View);
            var opened = new Window
            {
                Owner = mainWindow, Title = "抖音作品互动", Content = panel, Width = 1060, Height = 720,
                Background = mainWindow.Background, Foreground = mainWindow.Foreground, FontFamily = mainWindow.FontFamily,
                ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            TrackInteractionWindow(opened);
            close.Click += delegate { opened.Close(); };
            opened.Closed += delegate { interactions.Dispose(); };
            opened.SourceInitialized += delegate { WindowController.UseDarkTitleBar(new WindowInteropHelper(opened).Handle); };
            opened.Loaded += async delegate
            {
                if (!await interactions.OpenAsync(work))
                {
                    info.Text = interactions.Error ?? "抖音作品暂时无法打开。";
                    return;
                }
                double deadline = PlaybackState.Now + 38;
                while (interactionWindow == opened && PlaybackState.Now < deadline)
                {
                    await System.Threading.Tasks.Task.Delay(400);
                    var details = await interactions.ReadAsync();
                    if (details != null && details.Ready)
                    {
                        info.Text = "抖音作品 " + work.Id;
                        RoomLog.Write("DOUYIN_PLAYER_INTERACTIONS id=" + work.Id + " comments=" + details.Comments +
                            " danmaku=" + details.Danmaku + " like=" + details.Like + " favorite=" + details.Favorite +
                            " follow=" + details.Follow + " share=" + details.Share);
                        if (!await interactions.LocateAsync(action) && interactionWindow == opened)
                            info.Text = "此作品当前未找到对应的抖音控件。";
                        return;
                    }
                }
                if (interactionWindow == opened)
                    info.Text = interactions.Error ?? "尚未读取到此作品的官方互动。";
            };
            opened.Show();
        }
    }
}
