using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private DouyinPlayer douyin;
        private DouyinWork douyinWork;
        private DouyinPlayer douyinSampling;
        private Point? shortTouchStart;
        private int shortTouchId;
        private long shortGestureSelection;
        private string lastDouyinOpeningRoute;
        private string shortRoomPrompt = "正在等待房间开始播放。";
        private string shortRoomAction;
        private bool shortPromptShowsShortcut;
        private bool canNavigateShort;
        private string shortLeaderLabel;
        private readonly ShortWheelGesture shortWheel = new ShortWheelGesture();
        public event Action<bool> ShortSwipe;

        public void SetShortRoomPrompt(string prompt, string action, bool showShortcut)
        {
            shortRoomPrompt = prompt;
            shortRoomAction = action;
            shortPromptShowsShortcut = showShortcut;
            RefreshShortRoomPrompt();
        }

        public void SetShortNavigationAccess(bool allowed)
        {
            if (canNavigateShort != allowed)
                shortWheel.Reset();
            canNavigateShort = allowed;
        }

        private void RefreshShortRoomPrompt()
        {
            if (!IsShortVideo || state.Viewing.Short.Work != null)
                return;
            var runtime = WebViewRuntime.Current.State;
            if (shortRoomAction != null && !runtime.CanUseWebView)
            {
                ShowWebViewAction(runtime);
                return;
            }
            ShowMessage(shortRoomPrompt);
            var button = Find<Button>("StartShortRoom");
            button.Content = shortRoomAction;
            button.ToolTip = shortPromptShowsShortcut ? Hint(PlayerShortcut.ShortNext, shortRoomAction) : null;
            button.Visibility = shortRoomAction == null ? Visibility.Collapsed : Visibility.Visible;
            if (shortRoomAction == null && shortRoomPrompt.Length == 0)
                cover.Visibility = Visibility.Collapsed;
        }

        public void SetShortLeader(string text)
        {
            shortLeaderLabel = text;
            if (IsShortVideo)
                UpdateShortLeaderLabel();
        }

        private void UpdateShortLeaderLabel()
        {
            bool hasLeader = !string.IsNullOrEmpty(shortLeaderLabel);
            var work = state.Viewing.Short.Work;
            name.Visibility = work == null ? Visibility.Collapsed : Visibility.Visible;
            if (work != null)
                name.Text = ShortPresentationTitle(work);
            UpdateSourceTitleVisibility(web != null && web.Settings);
            episodeName.Visibility = hasLeader ? Visibility.Visible : Visibility.Collapsed;
            episodeName.Text = shortLeaderLabel ?? "";
            AutomationProperties.SetHelpText(episodeName, "");
        }

        private void UpdateSourceTitleVisibility(bool officialPage)
        {
            bool hasTitle = IsShortVideo ? state.Viewing.Short.Work != null : name.Text.Length > 0;
            Find<Border>("SourceTitle").Visibility = !officialPage && hasTitle ? Visibility.Visible : Visibility.Collapsed;
        }

        private string ShortPlaybackStatusText()
        {
            if (roomSyncStatus != null || state.Viewing.Short.Work == null)
                return roomSyncStatus ?? "";
            return state.Playing ? "播放中" : "已暂停";
        }

        private bool IsShortVideo
        {
            get { return state != null && state.Viewing != null && state.Viewing.Mode == RoomMode.ShortVideo; }
        }

        private void AttachShortPlayerControls()
        {
            AttachWorkSocialControls();
            InitializeShortPresentation();
            Find<Button>("ShortPrevious").Click += delegate { NoticeShortInput(false); };
            Find<Button>("ShortNext").Click += delegate { NoticeShortInput(true); };
            chrome.PreviewMouseWheel += delegate(object sender, MouseWheelEventArgs args)
            {
                if (!CanSwipeSurface() || !IsShortGestureTarget(args.OriginalSource as DependencyObject))
                {
                    shortWheel.Reset();
                    return;
                }
                args.Handled = true;
                int steps = shortWheel.Push(args.Delta, PlaybackState.Now);
                for (int i = 0; i < Math.Abs(steps); i++)
                    InvokeShortSwipe(steps < 0);
            };
            chrome.PreviewTouchDown += delegate(object sender, TouchEventArgs args)
            {
                if (!IsShortGestureTarget(args.OriginalSource as DependencyObject) || !CanSwipeSurface())
                    return;
                shortTouchStart = args.GetTouchPoint(chrome).Position;
                if (IsCaptionPoint(shortTouchStart.Value))
                {
                    shortTouchStart = null;
                    return;
                }
                shortTouchId = args.TouchDevice.Id;
                shortGestureSelection = state.Viewing.Short.Selection;
                if (!args.TouchDevice.Capture(chrome))
                    shortTouchStart = null;
                else
                    args.Handled = true;
            };
            chrome.PreviewTouchMove += delegate(object sender, TouchEventArgs args)
            {
                if (shortTouchId != args.TouchDevice.Id || !shortTouchStart.HasValue)
                    return;
                var start = shortTouchStart.Value;
                var end = args.GetTouchPoint(chrome).Position;
                var movement = end - start;
                if (shortDrag || Math.Abs(movement.Y) > Math.Max(8, Math.Abs(movement.X)))
                    MoveShortDrag(movement.Y);
                args.Handled = true;
            };
            chrome.LostTouchCapture += delegate(object sender, TouchEventArgs args)
            {
                if (shortTouchId != args.TouchDevice.Id || !shortTouchStart.HasValue)
                    return;
                shortTouchStart = null;
                ReleaseShortDrag();
            };
            chrome.PreviewTouchUp += delegate(object sender, TouchEventArgs args)
            {
                if (shortTouchId != args.TouchDevice.Id)
                    return;
                var start = shortTouchStart;
                shortTouchStart = null;
                if (!start.HasValue)
                    return;
                args.TouchDevice.Capture(null);
                args.Handled = true;
                surfacePress = null;
                var end = args.GetTouchPoint(chrome).Position;
                if (IsCurrentShortGesture() && CanSwipeSurface() && IsVerticalSwipe(start.Value, end))
                    InvokeShortSwipe(end.Y < start.Value.Y);
                else if (!shortDrag && (end - start.Value).Length < SystemParameters.MinimumVerticalDragDistance)
                    TogglePlaybackControls();
                ReleaseShortDrag();
            };
        }

        private bool IsCurrentShortGesture()
        {
            return IsShortVideo && shortGestureSelection == state.Viewing.Short.Selection;
        }

        private bool CanSwipeSurface()
        {
            return IsShortVideo && !ViewingPanelOpen && !volumeFlyout.IsVisible && !ShortcutMenuOpen &&
                !WorkSocialOpen && !Chat.ComposerOpen && !ViewerFocus.IsEditor(Keyboard.FocusedElement as DependencyObject) &&
                listeningSlot == null && !dragging &&
                !SocialExtrasOpen && !SocialFollowConfirmationOpen && (web == null || !web.Settings);
        }

        private bool IsShortGestureTarget(DependencyObject target)
        {
            if (target == chrome)
                return true;
            // The media cover and non-interactive WPF text sit above the same video surface.
            bool surfaceText = target is TextBlock || target is FrameworkContentElement || ViewerFocus.Within(target, cover);
            if (!surfaceText || Chat.IsFromChat(target))
                return false;
            for (var ancestor = target; ancestor != null && ancestor != chrome;)
            {
                if (ancestor is ButtonBase || ancestor is RangeBase || ancestor is Selector ||
                    ancestor is MenuItem || ViewerFocus.IsEditor(ancestor))
                    return false;
                var content = ancestor as FrameworkContentElement;
                ancestor = content != null ? content.Parent :
                    ancestor is Visual ? VisualTreeHelper.GetParent(ancestor) : null;
            }
            return true;
        }

        private bool ViewingPanelOpen
        {
            get { return sidebar.IsVisible || morePanel.IsVisible || danmakuPanel.IsVisible || ViewingFlyout.IsVisible; }
        }

        private static bool IsVerticalSwipe(Point start, Point end)
        {
            double height = Math.Abs(start.Y - end.Y);
            return height > 56 && Math.Abs(end.X - start.X) < height;
        }

        private void InvokeShortSwipe(bool forward)
        {
            if (!canNavigateShort)
                return;
            NoticeShortInput(forward);
            var swipe = ShortSwipe;
            if (swipe != null)
                swipe(forward);
        }

        private async void OpenDouyin(DouyinWork work, ShortPreload prepared = null, bool preferModal = false,
            ShortWork retainShort = null)
        {
            var openingGeneration = mediaGeneration + 1;
            CloseMedia(keepShortBackdrop: inRoom && shortSlide == null, retainShort: retainShort);
            if (mediaGeneration != openingGeneration)
            {
                if (prepared != null)
                    ReleaseShortPreload(prepared);
                return;
            }
            douyinWork = work;
            if (!WebViewRuntime.Current.State.CanUseWebView)
            {
                if (prepared != null)
                    ReleaseShortPreload(prepared);
                lastDouyinOpeningRoute = null;
                SetMediaName("抖音 · " + work.Id);
                BlockWebPlayback();
                return;
            }
            var opened = prepared == null ? new DouyinPlayer() : prepared.Douyin;
            douyin = opened;
            opened.MediaInput += OnMediaInput;
            opened.ShortcutInput += OnWebShortcut;
            if (prepared == null)
                MountShortPreload(opened.View);
            var navigation = prepared == null ? opened.OpenAsync(work, preferModal, prioritizeFrame: true) : null;
            SetMediaName("抖音 · " + work.Id);
            webOpening = PlaybackState.Now;
            TrackShortOpening(prepared);
            if (prepared != null)
                opened.ResumePreparedPlayback();
            opened.BeginForeground(state.Viewing.Short.Selection, webOpening, WebOpenTimeout, MountShortPreload, previous =>
            {
                shortNativeMotion.Reset();
                PositionShortPreload(previous);
                shortForegroundRevealed = false;
                shortForegroundInViewport = false;
                shortPlayableStamp = 0;
                RenderShortPages();
            });
            ShowMessage("画面准备中");
            UpdateControls();
            if (douyin != opened)
                return;
            if (navigation != null)
                await navigation;
            if (douyin == opened)
                UpdateDouyin();
        }

        private void ReopenCurrentShort(bool localRetry = false)
        {
            var work = IsShortVideo ? state.Viewing.Short.Work : null;
            if (work == null)
                return;
            if (localRetry)
                shortSelectionOpening = PlaybackState.Now;
            if (work.Platform == ShortPlatform.Douyin)
            {
                DouyinWork requested;
                if (DouyinWork.TryParse(work.DouyinId, out requested))
                    OpenDouyin(requested, preferModal: lastDouyinOpeningRoute == "detail");
            }
            else if (source != null && source.IsWeb)
                OpenWeb(source);
        }

        private async void UpdateDouyin()
        {
            var opened = douyin;
            if (opened == null || holdingForSolo || !IsShortVideo || state.Viewing.Short.Work == null ||
                state.Viewing.Short.Work.Platform != ShortPlatform.Douyin || state.Viewing.Short.Work.DouyinId != douyinWork.Id)
                return;
            long selection = state.Viewing.Short.Selection;
            lastDouyinOpeningRoute = opened.Route;
            opened.CheckForegroundDeadline();
            if (opened.Error != null)
            {
                if (opened.View.Visibility != Visibility.Hidden)
                {
                    RoomLog.Write("DOUYIN_PLAYER_ERROR id=" + douyinWork.Id + " " + opened.Error);
                    duration = 0;
                    opened.View.Visibility = Visibility.Hidden;
                    ShowPlaybackFailure(opened.Error);
                    UpdateControls();
                }
                return;
            }
            var now = PlaybackState.Now;
            if (ShortHandoffPending || douyinSampling == opened || now < webSampleAfter)
                return;
            var room = state;
            long serial = webSerial;
            double target = Math.Max(0, StartingShortAtSavedPosition || !inRoom && !shortForegroundPresented ?
                room.Position : room.PositionAt(now));
            if (!shortForegroundPresented && shortForegroundRevealed && shortPlayableStamp != (ulong)opened.NavigationStamp)
            {
                shortNativeMotion.Reset();
                PositionShortPreload(opened.View);
                shortForegroundRevealed = shortForegroundInViewport = false;
                RenderShortPages();
            }
            douyinSampling = opened;
            webSampleAfter = now + ShortOpeningSampleInterval;
            DouyinPlaybackSample sample;
            try
            {
                sample = await opened.StepAsync(target, room.Playing, serial, room.Rate, volume.Value / 100,
                    muted || !shortForegroundPresented, measurePresentation: CanMeasureShortPresentation,
                    firstShortFrame: !shortForegroundPresented, replayHistory: StartingShortAtSavedPosition);
            }
            finally { if (douyinSampling == opened) douyinSampling = null; }
            if (douyin != opened || serial != webSerial || holdingForSolo || !IsShortVideo ||
                state.Viewing.Short.Selection != selection)
                return;
            ObserveShortOpeningStage(sample == null ? null : sample.OpeningStage);
            if (sample == null || !sample.Ready || sample.Mismatch || sample.WorkId != douyinWork.Id)
            {
                ObserveWebPlayback(false, false, false, target, 0);
                return;
            }
            bool opening = duration == 0;
            bool awaitingFrame = !shortForegroundPresented;
            int stamp = opened.NavigationStamp;
            if (awaitingFrame && (stamp == 0 || !DouyinPlayer.IsAtTarget(sample, target, room.Playing)))
                return;
            if (!sample.Seeking)
            {
                if (awaitingFrame && CheckingRetainedShortStamp)
                    shortPlayableStamp = (ulong)stamp;
                ReadWebVideoAspect(sample.Width, sample.Height);
                ObserveShortForeground(opened.View, (ulong)stamp, sample.Frames, sample.Presented,
                    sample.Position, sample.Duration, sample.BufferedSeconds);
            }
            if (douyin != opened || holdingForSolo || !IsShortVideo || state.Viewing.Short.Selection != selection)
                return;
            if (awaitingFrame)
            {
                if (!shortForegroundPresented)
                    return;
                opened.ConfirmForeground(stamp);
            }
            if (serial != webSerial)
                return;
            if (opening)
            {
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
            ObserveWebPlayback(!sample.Seeking, sample.Paused, atEnd, target, sample.Position);
            if (!recoveringEnd && !opening && shortForegroundPresented && sample.Ended && room.Playing &&
                target >= duration - .85 && webEndedTimeline != room.Timeline)
            {
                webEndedTimeline = room.Timeline;
                RoomLog.Write("PLAYER_VIDEO_ENDED DOUYIN " + room);
                reportVideoEnd(room.Timeline);
            }
            UpdateControls();
        }

        private void ClosePlatformEffects(bool holdPresentedFrame)
        {
            var closed = douyin;
            douyin = null;
            douyinWork = null;
            if (closed != null)
            {
                closed.MediaInput -= OnMediaInput;
                closed.ShortcutInput -= OnWebShortcut;
                if (holdPresentedFrame)
                {
                    closed.HoldFrame();
                    HoldShortBackdrop(closed.View, closed);
                }
                else
                {
                    surface.Children.Remove(closed.View);
                    closed.Dispose();
                }
            }
        }
    }
}
