using System;
using System.Globalization;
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
        private Button workSocialAnchor;
        private string workSocialAction;
        private bool workSocialShown, workSocialCommentsReported;
        private bool? workLiked, workFavorited, likeBeforeRequest;
        private bool likeInProgress;
        private double likeDeadline, workSocialDeadline, nextSocialRead;
        private long workSocialRevision, likeRevision;
        private Task socialPoll;

        private const double SocialTop = 62;
        private const double SocialBottom = 72;
        private const double SocialOuterRight = 68;
        private const double SocialWidth = 370;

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
            Find<Button>("ShortLike").Click += async delegate { await ToggleWorkLike(); };
            Find<Button>("ShortComments").Click += delegate { OpenWorkSocial("comments", Find<Button>("ShortComments")); };
            Find<Button>("ShortFavorite").Click += delegate { OpenWorkSocial("favorite", Find<Button>("ShortFavorite")); };
            Find<Button>("CloseWorkSocial").Click += delegate { CloseWorkSocial(restoreFocus: true); };
            workSocialPanel = Find<Border>("WorkSocialPanel");
            workSocialStatus = Find<TextBlock>("WorkSocialStatus");
            chrome.SizeChanged += delegate { LayoutWorkSocial(); };
        }

        private Task<WorkSocialState> WorkSocialAsync(string action)
        {
            double right = SocialOuterRight - surface.Margin.Right;
            string key = workSocialRevision.ToString(CultureInfo.InvariantCulture);
            if (web != null)
                return web.SocialAsync(action, right, key);
            if (douyin != null)
                return douyin.SocialAsync(action, right, key);
            return Task.FromResult<WorkSocialState>(null);
        }

        private async Task ToggleWorkLike()
        {
            if (!WorkSocialAvailable || likeInProgress)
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
                ShowSocialFeedback(result != null && result.Outcome == "signed-out"
                    ? "请先在账号管理登录，再点赞。" : "当前作品暂时无法点赞。");
            }
            DrawSocialIcons();
        }

        private void OpenWorkSocial(string action, Button anchor)
        {
            if (!WorkSocialAvailable)
                return;
            bool toggleOff = workSocialAction == action;
            DismissPanels();
            CloseBiliInteractionMenu();
            if (toggleOff)
                return;
            workSocialRevision++;
            workSocialAnchor = anchor;
            workSocialAction = action;
            workSocialDeadline = PlaybackState.Now + 12;
            nextSocialRead = 0;
            SetSocialPanelStatus(action == "comments" ? "正在读取评论…" : "正在读取收藏夹…");
            AutomationProperties.SetName(workSocialPanel, action == "comments" ? "评论" : "收藏夹");
            workSocialPanel.Visibility = Visibility.Visible;
            LayoutWorkSocial();
            ShowPlaybackControls();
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
            var page = web != null ? web.View : douyin != null ? douyin.View : null;
            if (page != null)
                InputMethod.SetIsInputMethodEnabled(page, enabled || web != null && web.Settings);
            if (!enabled)
                chrome.Background = web != null && web.Settings ? Brushes.Transparent : SurfaceInput;
        }

        private async void CloseWorkSocial(bool restoreFocus = false)
        {
            if (!WorkSocialOpen)
                return;
            var anchor = workSocialAnchor;
            workSocialAnchor = null;
            workSocialAction = null;
            workSocialRevision++;
            workSocialShown = workSocialCommentsReported = false;
            workSocialPanel.Visibility = Visibility.Collapsed;
            SetSocialPageInput(false);
            var closing = WorkSocialAsync("close");
            if (restoreFocus && anchor != null && anchor.IsVisible && (mainWindow.IsActive || overlay.Window.IsActive))
            {
                overlay.Window.Activate();
                Keyboard.Focus(anchor);
            }
            await closing;
        }

        private void ResetWorkSocial()
        {
            CloseWorkSocial();
            likeRevision++;
            likeInProgress = false;
            workLiked = workFavorited = null;
            nextSocialRead = 0;
            socialPoll = null;
            DrawSocialIcons();
        }

        private void UpdateWorkSocial()
        {
            if (!WorkSocialAvailable)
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
            if (!WorkSocialOpen && !controlsVisible && !likeInProgress)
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
                workLiked = result.Liked;
                workFavorited = result.Favorited;
                if (likeInProgress && workLiked.HasValue && likeBeforeRequest != workLiked && !double.IsInfinity(likeDeadline))
                    likeInProgress = false;
                DrawSocialIcons();
            }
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
                    if (keyboardNavigation && (mainWindow.IsActive || overlay.Window.IsActive))
                        (web != null ? web.View : douyin.View).Focus();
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
                }
                if (unavailable)
                    workSocialDeadline = PlaybackState.Now;
                SetSocialPanelStatus(wasSignedOut ? "请先在账号管理登录，再选择收藏夹。" :
                    workSocialAction == "comments" ? "暂时无法打开当前作品的官方评论。" : "暂时无法打开当前作品的官方收藏夹。");
            }
            else if (workSocialShown)
            {
                workSocialShown = false;
                workSocialDeadline = PlaybackState.Now + 5;
                SetSocialPageInput(false);
                SetSocialPanelStatus("正在重新读取官方控件…");
            }
        }

        private void ShowSocialFeedback(string message)
        {
            ShowRoomFeedback(message, (Brush)mainWindow.FindResource("EpisodeError"));
        }

        private void DrawSocialIcons()
        {
            var like = Find<Button>("ShortLike");
            var favorite = Find<Button>("ShortFavorite");
            like.IsEnabled = !likeInProgress;
            SetSocialIcon(like, workLiked == true, workLiked == true ? "取消点赞" : "点赞");
            SetSocialIcon(favorite, workFavorited == true, workFavorited == true ? "管理收藏夹" : "收藏夹");
        }

        private void SetSocialIcon(Button button, bool selected, string name)
        {
            var path = (System.Windows.Shapes.Path)button.Content;
            path.Fill = selected ? (Brush)mainWindow.FindResource("CinemaAccent") : null;
            AutomationProperties.SetName(button, name);
            button.ToolTip = name;
            AutomationProperties.SetItemStatus(button, selected ? "已选中" : "");
        }
    }
}
