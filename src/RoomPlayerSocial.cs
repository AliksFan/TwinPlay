using System;
using System.Globalization;
using System.Windows.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private Border workSocialPanel;
        private TextBlock workSocialStatus;
        private Button workSocialAnchor, workSocialResize;
        private string workSocialAction;
        private bool workSocialShown, workSocialCommentsReported, workSocialExpanded;
        private bool? workLiked, workFavorited, likeBeforeRequest;
        private bool likeInProgress;
        private double likeDeadline, workSocialDeadline, nextSocialRead;
        private long workSocialRevision, likeRevision;
        private Task socialPoll;
        private readonly DispatcherTimer loginHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };

        private const double SocialTop = 62;
        private const double SocialBottom = 72;
        private const double SocialOuterRight = 68;
        private const double SocialWidth = 370;

        public bool IsReadingWorkComments { get { return workSocialAction == "comments"; } }
        public event Action SocialNavigationChanged;

        private bool WorkSocialOpen { get { return workSocialAction != null; } }
        private bool WorkSocialAvailable
        {
            get
            {
                return duration > 0 && !holdingForSolo &&
                    (web != null && !web.Settings && web.Error == null && web.View.IsVisible ||
                        douyin != null && douyin.Error == null && douyin.View.IsVisible);
            }
        }

        private void AttachWorkSocialControls()
        {
            Find<Button>("CloseWorkSocial").Click += delegate { CloseWorkSocial(restoreFocus: true); };
            workSocialPanel = Find<Border>("WorkSocialPanel");
            AttachSocialRail();
            workSocialStatus = Find<TextBlock>("WorkSocialStatus");
            workSocialResize = Find<Button>("ResizeWorkSocial");
            workSocialResize.Click += delegate
            {
                workSocialExpanded = !workSocialExpanded;
                LayoutWorkSocial();
                nextSocialRead = 0;
            };
            chrome.SizeChanged += delegate { LayoutWorkSocial(); };
            loginHintTimer.Tick += delegate { ClearAccountLoginHint(); };
            Find<Button>("ShowAccounts").Click += delegate { ClearAccountLoginHint(); };
        }

        private Task<WorkSocialState> WorkSocialAsync(string action, string expectedAuthor = null)
        {
            double right = SocialOuterRight - surface.Margin.Right;
            double width = WorkSocialOpen ? workSocialPanel.Width : SocialWidth;
            string key = workSocialRevision.ToString(CultureInfo.InvariantCulture);
            var context = CreateSocialContext(action);
            context.ExpectedAuthor = expectedAuthor;
            if (web != null)
                return web.SocialAsync(action, right, width, key, context);
            if (douyin != null)
                return douyin.SocialAsync(action, right, width, key, context);
            return Task.FromResult<WorkSocialState>(null);
        }

        private async Task ToggleWorkLike()
        {
            if (!WorkSocialAvailable || likeInProgress || !CanUseSocialAccount())
                return;
            CloseWorkSocial();
            var generation = mediaGeneration;
            var revision = ++likeRevision;
            likeInProgress = true;
            likeDeadline = double.PositiveInfinity;
            DrawSocialIcons();
            var result = await WorkSocialAsync("like");
            if (generation != mediaGeneration || revision != likeRevision)
                return;
            if (result != null && result.Outcome == "requested")
            {
                likeBeforeRequest = result.Liked;
                likeDeadline = PlaybackState.Now + 5;
                nextSocialRead = 0;
            }
            else
            {
                likeInProgress = false;
                bool signedOut = result != null && result.Outcome == "signed-out";
                if (signedOut)
                    HintAccountLogin(web != null ? "B 站" : "抖音");
                ShowSocialFeedback(signedOut ? "未登录，请在右上角「账号管理」登录。" : "点赞暂不可用。");
            }
            DrawSocialIcons();
        }

        private void OpenWorkSocial(string action, Button anchor)
        {
            if (!WorkSocialAvailable)
                return;
            if (CurrentSocialSession.Suspended || action == "favorite" && !CanUseSocialAccount())
                return;
            bool toggleOff = workSocialAction == action;
            DismissPanels();
            if (toggleOff)
                return;
            workSocialRevision++;
            workSocialAnchor = anchor;
            workSocialAction = action;
            workSocialDeadline = PlaybackState.Now + 12;
            nextSocialRead = 0;
            string label = WorkSocialLabel(action);
            SetSocialPanelStatus("正在读取" + label + "…");
            AutomationProperties.SetName(workSocialPanel, label);
            UpdateSocialNavigation();
            workSocialPanel.Visibility = Visibility.Visible;
            LayoutWorkSocial();
            ShowPlaybackControls();
        }

        private static string WorkSocialLabel(string action)
        {
            switch (action)
            {
                case "comments": return "评论";
                case "favorite": return "收藏夹";
                case "coin": return "投币";
                case "danmaku-keywords": return "屏蔽词";
                case "danmaku-sync": return "账号屏蔽列表";
                case "danmaku-advanced": return "更多弹幕设置";
                default: return "弹幕";
            }
        }

        private void UpdateSocialNavigation()
        {
            UpdateEpisodeStepAccess();
            if (SocialNavigationChanged != null)
                SocialNavigationChanged();
        }

        private void SetSocialPanelStatus(string message)
        {
            if (workSocialStatus.Text == message && (message.Length != 0 || workSocialPanel.Background == null))
                return;
            workSocialStatus.Text = message;
            AutomationProperties.SetName(workSocialStatus, message);
            workSocialStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            workSocialPanel.Background = message.Length == 0 ? null : (Brush)mainWindow.FindResource("Panel");
        }

        private void LayoutWorkSocial()
        {
            if (!WorkSocialOpen)
                return;
            double width = Math.Max(0, Math.Min(SocialWidth, chrome.ActualWidth - SocialOuterRight - surface.Margin.Left - 12));
            double compact = Math.Min(width, Math.Max(220, chrome.ActualWidth - 365));
            workSocialResize.Visibility = width - compact < 1 ? Visibility.Collapsed : Visibility.Visible;
            workSocialResize.Content = workSocialExpanded ? "›" : "‹";
            workSocialResize.ToolTip = workSocialExpanded ? "收回到紧凑宽度" : "展开互动浮层";
            AutomationProperties.SetName(workSocialResize, (string)workSocialResize.ToolTip);
            width = workSocialExpanded ? width : compact;
            if (workSocialPanel.Width != width)
                nextSocialRead = 0;
            workSocialPanel.Width = width;
            if (!workSocialShown)
                return;
            var bounds = new RectangleGeometry(new Rect(0, 0, chrome.ActualWidth, chrome.ActualHeight));
            var hole = new RectangleGeometry(new Rect(Math.Max(0, chrome.ActualWidth - SocialOuterRight - width),
                SocialTop, width, Math.Max(0, chrome.ActualHeight - SocialTop - SocialBottom)));
            var shape = new CombinedGeometry(GeometryCombineMode.Exclude, bounds, hole);
            var brush = new DrawingBrush(new GeometryDrawing(SurfaceInput, null, shape))
            {
                Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top
            };
            brush.Freeze();
            chrome.Background = brush;
        }

        private void SetSocialPageInput(bool enabled)
        {
            if (douyin != null)
                douyin.SetSocialInput(enabled);
            if (!enabled)
                chrome.Background = web != null && web.Settings ? Brushes.Transparent : SurfaceInput;
        }

        private async void CloseWorkSocial(bool restoreFocus = false)
        {
            if (!WorkSocialOpen)
                return;
            var anchor = workSocialAnchor;
            workSocialAnchor = null;
            bool wasReading = IsReadingWorkComments;
            workSocialAction = null;
            activeSocialDraft = null;
            workSocialRevision++;
            workSocialShown = workSocialCommentsReported = false;
            workSocialPanel.Visibility = Visibility.Collapsed;
            SetSocialPageInput(false);
            var closing = WorkSocialAsync("close");
            if (wasReading)
                UpdateSocialNavigation();
            if (restoreFocus && anchor != null && anchor.IsVisible && !ViewerFocus.IsEditor(Keyboard.FocusedElement as DependencyObject) &&
                (mainWindow.IsActive || overlay.Window.IsActive) && !chrome.IsKeyboardFocused)
            {
                overlay.Window.Activate();
                ViewerFocus.ReturnToSurface(anchor);
            }
            await closing;
        }

        private void ResetWorkSocial()
        {
            if (!WorkSocialOpen)
                workSocialRevision++;
            CloseWorkSocial();
            ResetSocialRailWork();
            ResetSocialFollow();
            likeRevision++;
            likeInProgress = false;
            workLiked = workFavorited = null;
            nextSocialRead = 0;
            socialPoll = null;
            DrawSocialIcons();
        }

        private void UpdateWorkSocial()
        {
            if (!WorkSocialAvailable || CurrentSocialSession.Suspended)
            {
                CloseWorkSocial();
                return;
            }
            var now = PlaybackState.Now;
            if (likeInProgress && now >= likeDeadline)
            {
                likeInProgress = false;
                DrawSocialIcons();
                ShowSocialFeedback("平台暂未确认点赞状态。");
            }
            if ((socialPoll != null && !socialPoll.IsCompleted) || now < nextSocialRead)
                return;
            nextSocialRead = now + (likeInProgress || WorkSocialOpen && !workSocialShown ? .4 : 1.25);
            string action = WorkSocialOpen && now < workSocialDeadline ? workSocialAction : "read";
            socialPoll = PollWorkSocial(action, mediaGeneration, workSocialRevision);
        }

        private async Task PollWorkSocial(string action, int generation, long revision)
        {
            var result = await WorkSocialAsync(action);
            if (generation != mediaGeneration || revision != workSocialRevision)
                return;
            if (result != null)
            {
                if (result.Liked != workLiked || result.Favorited != workFavorited)
                {
                    RoomLog.Write("WORK_SOCIAL_STATE platform=" + (web != null ? "bilibili" : "douyin") +
                        " liked=" + result.Liked + " favorited=" + result.Favorited);
                }
                ReadSocialRailWork(result);
                workLiked = result.Liked;
                workFavorited = result.Favorited;
                if (likeInProgress && workLiked.HasValue && likeBeforeRequest != workLiked && !double.IsInfinity(likeDeadline))
                    likeInProgress = false;
                DrawSocialIcons();
            }
            CheckSocialFollow(result);
            if (!WorkSocialOpen)
                return;
            if (result != null && (result.Outcome == "mismatch" || result.Outcome == "closed"))
            {
                CloseWorkSocial();
                return;
            }
            if (result != null && result.Shown)
            {
                if (!workSocialShown)
                {
                    workSocialShown = true;
                    SetSocialPanelStatus("");
                    LayoutWorkSocial();
                    SetSocialPageInput(true);
                    RoomLog.Write("WORK_SOCIAL_PANEL platform=" + (web != null ? "bilibili" : "douyin") + " action=" + action);
                }
                if (result.CommentCount > 0 && !workSocialCommentsReported)
                {
                    workSocialCommentsReported = true;
                    RoomLog.Write("WORK_SOCIAL_COMMENTS platform=" + (web != null ? "bilibili" : "douyin") +
                        " count=" + result.CommentCount);
                }
                workSocialDeadline = double.PositiveInfinity;
                return;
            }
            bool signedOut = result != null && result.Outcome == "signed-out";
            bool unavailable = result != null && result.Outcome == "unavailable";
            if (signedOut || unavailable || PlaybackState.Now >= workSocialDeadline)
            {
                bool wasSignedOut = signedOut || workSocialDeadline == 0;
                if (signedOut && workSocialDeadline != 0)
                {
                    RoomLog.Write("WORK_SOCIAL_SIGNED_OUT platform=" + (web != null ? "bilibili" : "douyin") +
                        " action=" + workSocialAction);
                    workSocialDeadline = 0;
                    HintAccountLogin(web != null ? "B 站" : "抖音");
                }
                if (unavailable)
                    workSocialDeadline = PlaybackState.Now;
                SetSocialPanelStatus(wasSignedOut ? "未登录，请在右上角「账号管理」登录。" :
                    WorkSocialLabel(workSocialAction) + "暂不可用。");
            }
            else if (workSocialShown)
            {
                workSocialShown = false;
                workSocialDeadline = PlaybackState.Now + 5;
                SetSocialPageInput(false);
                SetSocialPanelStatus("正在重新读取官方控件…");
            }
        }

        private void HintAccountLogin(string platform)
        {
            var button = Find<Button>("ShowAccounts");
            string hint = platform + " · 登录后可使用此功能";
            AutomationProperties.SetHelpText(button, hint);
            button.ToolTip = "账号管理 · " + hint;
            Find<FrameworkElement>("AccountsLoginMark").Visibility = Visibility.Visible;
            ShowPlaybackControls();
            loginHintTimer.Stop();
            loginHintTimer.Start();
        }

        private void ClearAccountLoginHint()
        {
            loginHintTimer.Stop();
            Find<FrameworkElement>("AccountsLoginMark").Visibility = Visibility.Collapsed;
            var button = Find<Button>("ShowAccounts");
            AutomationProperties.SetHelpText(button, "");
            button.ToolTip = AutomationProperties.GetName(button);
        }

        private void ShowSocialFeedback(string message)
        {
            ShowSocialRailFeedback(message);
        }
    }
}
