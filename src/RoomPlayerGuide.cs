using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private const double GuideWidth = 258;
        private const double GuideGap = 10;
        private readonly PlayerGuidePreferences guide = new PlayerGuidePreferences();
        private Canvas guideLayer;
        private StackPanel guideSidebar, guideSourceChoices;
        private Border guideCard;
        private Rectangle guideOutline;
        private TextBlock guideTitle, guideBody, guideEnabledLabel;
        private Button guideDismiss, guideDisable, guideToggle;
        private GuideTopic? activeGuide;
        private FrameworkElement[] guideNotices;
        private ListBox guideEpisodes;
        private ItemsControl guideMembers;
        private Button guideSoloMode, guideRoomMode, guideCopy, guideEpisodeMore, guideSourceButton, guideChat;
        private FrameworkElement guideHostModes;

        private void InitializeGuide()
        {
            guideLayer = Find<Canvas>("GuideLayer");
            guideSidebar = Find<StackPanel>("GuideSidebar");
            guideCard = Find<Border>("GuideCard");
            guideOutline = Find<Rectangle>("GuideOutline");
            guideTitle = Find<TextBlock>("GuideTitle");
            guideBody = Find<TextBlock>("GuideBody");
            guideDismiss = Find<Button>("GuideDismiss");
            guideDisable = Find<Button>("GuideDisable");
            guideToggle = Find<Button>("GuideToggle");
            guideEnabledLabel = Find<TextBlock>("GuideEnabledLabel");
            guideEpisodes = Find<ListBox>("EpisodeList");
            guideMembers = Find<ItemsControl>("Members");
            guideSoloMode = Find<Button>("SoloModeButton");
            guideRoomMode = Find<Button>("RoomModeButton");
            guideCopy = Find<Button>("CopyRoomCode");
            guideEpisodeMore = Find<Button>("EpisodeMore");
            guideSourceButton = Find<Button>("ShowShortSources");
            guideChat = Find<Button>("OpenRoomChat");
            guideHostModes = Find<FrameworkElement>("HostModeSettings");
            guideNotices = new[] { returnFromWeb as FrameworkElement, roomFeedback, Find<Border>("WebViewNotice"),
                Find<Border>("RoomConnectionNotice"), Find<Border>("MemberPlaybackNotice"),
                Find<Border>("ShortSourceNotice"),
                Find<Button>("RetryShortWork"), Find<Button>("MediaWebViewAction"), Find<TextBlock>("EpisodeNotice"),
                Find<DockPanel>("EpisodeEditResult") };

            guideDismiss.Click += delegate
            {
                if (activeGuide.HasValue)
                    CompleteGuide(activeGuide.Value);
            };
            guideDisable.Click += delegate { SaveGuideChange(guide.SetEnabled(false)); };
            guideToggle.Click += delegate { SaveGuideChange(guide.SetEnabled(!guide.Enabled)); };
            Find<Button>("GuideRestart").Click += delegate
            {
                bool saved = guide.Restart();
                SaveGuideChange(saved);
                if (saved)
                    ShowRoomFeedback("已重新开启操作引导，相关操作出现时会显示提示。", mainWindow.Foreground);
            };
            Chat.Composer.IsVisibleChanged += delegate
            {
                if (Chat.ComposerOpen)
                    CompleteGuide(GuideTopic.Chat);
            };
            UpdateGuideSetting();
            chrome.LayoutUpdated += delegate { RefreshGuide(); };
        }

        public void SetGuideSourceChoices(StackPanel choices)
        {
            guideSourceChoices = choices;
        }

        public void CompleteGuide(GuideTopic topic)
        {
            if (!guide.ShouldShow(topic))
                return;
            SaveGuideChange(guide.Complete(topic));
            if (activeGuide == topic)
                HideGuide();
        }

        private void SaveGuideChange(bool saved)
        {
            UpdateGuideSetting();
            if (!guide.Enabled)
                HideGuide();
            if (!saved)
                ShowRoomFeedback("操作引导设置无法保存，本次仍会生效。", mainWindow.Foreground);
        }

        private void UpdateGuideSetting()
        {
            string label = guide.Enabled ? "开启" : "关闭";
            guideEnabledLabel.Text = label;
            AutomationProperties.SetName(guideToggle, "操作引导 · " + label);
        }

        private void HideGuide()
        {
            activeGuide = null;
            guideCard.Visibility = Visibility.Hidden;
            guideSidebar.Visibility = guideOutline.Visibility = Visibility.Collapsed;
        }

        private bool DismissActiveGuide()
        {
            if (!activeGuide.HasValue)
                return false;
            CompleteGuide(activeGuide.Value);
            return true;
        }

        private bool GuideWindowAvailable()
        {
            var layer = PresentationSource.FromVisual(chrome) as HwndSource;
            var owner = PresentationSource.FromVisual(mainWindow) as HwndSource;
            return chrome.IsVisible && mainWindow.WindowState != WindowState.Minimized &&
                layer != null && owner != null && IsWindowEnabled(layer.Handle) && IsWindowEnabled(owner.Handle);
        }

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr handle);

        private void RefreshGuide()
        {
            if (!guide.Enabled || !controlsVisible || !chrome.IsVisible || waitingForWebView || playbackFailed ||
                morePanel.IsVisible || danmakuPanel.IsVisible || volumeFlyout.IsVisible || ShortcutMenuOpen ||
                WorkSocialOpen || SocialExtrasOpen || SocialFollowConfirmationOpen || Chat.ComposerOpen ||
                listeningSlot != null || dragging || Mouse.Captured != null && !ViewerFocus.Within(Mouse.Captured as DependencyObject, guideCard) ||
                ViewerFocus.IsEditor(Keyboard.FocusedElement as DependencyObject) ||
                web != null && web.Settings || biliQualityMenu != null && biliQualityMenu.IsOpen ||
                guideNotices.Any(item => item.IsVisible) || !GuideWindowAvailable())
            {
                HideGuide();
                return;
            }

            if (sidebar.IsVisible)
            {
                if (roomHost && guideCopy.IsVisible)
                {
                    if (!guideHostModes.IsVisible &&
                        (TryGuide(GuideTopic.Permission, GuidePermissionAnchor(), "一起控制播放",
                            "从成员的「更多操作」选「授予控制」。朋友也能暂停、拖进度或切换内容。", "仅跟随") ||
                         TryGuide(GuideTopic.Invite, guideCopy, "邀请朋友一起看",
                            "用「复制房间号」把房间号发给朋友。请朋友点「加入房间」后输入。", "跳过") ||
                         TryGuide(GuideTopic.Mode, guideRoomMode, "切换观看模式",
                            "点当前观看模式，选择「自由同看」「放映厅」或「短视频」。", "跳过")))
                        return;
                }
                else if (guideEpisodeMore.IsVisible && guideEpisodes.Items.OfType<EpisodePanel.EpisodeRow>()
                    .Any(row => !row.IsEmpty) &&
                    TryGuide(GuideTopic.Episodes, guideEpisodes, "整理分集",
                        "拖动片名可排序。按住 Shift 加选，按 Delete 将所选位置设为空位。", "知道了"))
                    return;
                HideGuide();
                return;
            }

            if (ViewingFlyout.IsVisible)
            {
                var choice = guideSourceChoices == null ? null :
                    guideSourceChoices.Children.OfType<CheckBox>().FirstOrDefault(item => item.IsVisible && item.IsEnabled);
                if (IsShortVideo && canNavigateShort && TryGuide(GuideTopic.ShortSources, choice,
                    "选自己的来源", "可以同时勾选多个可用频道。", "知道了"))
                    return;
                HideGuide();
                return;
            }

            if (IsShortVideo && canNavigateShort)
            {
                string keys = ShortcutKeys(PlayerShortcut.ShortNext);
                bool hasWork = state.Viewing.Short.Work != null;
                if (hasWork && TryGuide(GuideTopic.ShortNext, shortNextButton, "换一条看看",
                    keys.Length == 0 ? "点「下一条」或在画面向上划。" :
                    "点「下一条」、向上划或按 " + keys + "。", "知道了"))
                    return;
                if (TryGuide(GuideTopic.ShortSources, guideSourceButton, "选自己的来源",
                    "打开「我的来源」，勾选一个或多个可用频道。", "知道了"))
                    return;
            }

            if (inRoom && !roomHost && ManualOffsetUnavailable == null &&
                TryGuide(GuideTopic.Alignment, moreButton, "画面对不上？",
                    "在「观看设置」中打开「对齐我的画面」。个人偏移只调整自己的画面。", "知道了"))
                return;

            if (inRoom && guideMembers.Items.Count > 1 && Chat.CanOpenComposer)
            {
                string keys = ShortcutKeys(PlayerShortcut.Chat);
                if (TryGuide(GuideTopic.Chat, guideChat, "边看边聊",
                    (keys.Length == 0 ? "点「打开房间聊天」" : "按 " + keys + " 或点「打开房间聊天」") +
                    "，输入消息后按 Enter 发送。", "知道了"))
                    return;
            }

            if (!inRoom && !IsShortVideo && TryGuide(GuideTopic.Mode, guideSoloMode, "切换观看模式",
                "点当前观看模式，可切换到「自由同看」「放映厅」或「短视频」。", "跳过"))
                return;
            HideGuide();
        }

        private FrameworkElement GuidePermissionAnchor()
        {
            if (!guide.ShouldShow(GuideTopic.Permission))
                return null;
            foreach (var member in guideMembers.Items.OfType<WindowController.MemberRow>())
            {
                if (member.CanChangePermission && !member.CanControl && !member.IsReconnecting)
                {
                    var card = guideMembers.ItemContainerGenerator.ContainerFromItem(member);
                    var more = FindGuideButton(card);
                    if (!GuideAnchorBounds(more).IsEmpty)
                        return more;
                }
            }
            return null;
        }

        private static FrameworkElement FindGuideButton(DependencyObject node)
        {
            if (node == null)
                return null;
            var button = node as Button;
            if (button != null && AutomationProperties.GetAutomationId(button) == "MemberMore")
                return button;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            {
                var match = FindGuideButton(VisualTreeHelper.GetChild(node, index));
                if (match != null)
                    return match;
            }
            return null;
        }

        private Rect GuideBounds(FrameworkElement element)
        {
            return element != null && element.IsVisible && element.ActualWidth > 0 && element.ActualHeight > 0 &&
                chrome.IsAncestorOf(element) ? element.TransformToAncestor(chrome).TransformBounds(
                    new Rect(0, 0, element.ActualWidth, element.ActualHeight)) : Rect.Empty;
        }

        private Rect GuideAnchorBounds(FrameworkElement target)
        {
            var bounds = GuideBounds(target);
            if (bounds.IsEmpty || !target.IsEnabled)
                return Rect.Empty;
            for (var parent = VisualTreeHelper.GetParent(target); parent != chrome && parent != null;
                parent = VisualTreeHelper.GetParent(parent))
                if (parent is ScrollContentPresenter)
                    bounds.Intersect(GuideBounds((ScrollContentPresenter)parent));
            bounds.Intersect(new Rect(chrome.RenderSize));
            return bounds.Width >= 18 && bounds.Height >= 18 ? bounds : Rect.Empty;
        }

        private bool TryGuide(GuideTopic topic, FrameworkElement target, string title, string body, string dismiss)
        {
            if (!guide.ShouldShow(topic))
                return false;
            var anchor = GuideAnchorBounds(target);
            if (anchor.IsEmpty)
                return false;

            var panel = GuideBounds(sidebar.IsVisible ? sidebar : ViewingFlyout);
            bool inline = sidebar.IsVisible && panel.Left < GuideWidth + 2 * GuideGap;
            Panel host = inline ? (Panel)guideSidebar : guideLayer;
            if (guideCard.Parent != host)
            {
                ((Panel)guideCard.Parent).Children.Remove(guideCard);
                host.Children.Add(guideCard);
            }

            var cardWidth = inline ? Math.Max(0, panel.Width - 24) : GuideWidth;
            if (guideCard.Width != cardWidth)
                guideCard.Width = cardWidth;
            guideCard.Padding = inline ? new Thickness(8, 4, 8, 3) : new Thickness(11, 8, 11, 5);
            guideTitle.FontSize = inline ? 13 : 14;
            guideBody.FontSize = inline ? 12 : 13;
            guideBody.Margin = inline ? new Thickness(0, 2, 0, 0) : new Thickness(0, 4, 0, 2);
            guideDismiss.MinHeight = guideDisable.MinHeight = inline ? 25 : 29;
            if (inline && topic == GuideTopic.Permission)
                body = "在成员的「更多操作」里选「授予控制」。";
            if (guideTitle.Text != title)
                guideTitle.Text = title;
            if (guideBody.Text != body)
                guideBody.Text = body;
            if (!Equals(guideDismiss.Content, dismiss))
                guideDismiss.Content = dismiss;
            guideCard.Measure(new Size(cardWidth, double.PositiveInfinity));

            if (!inline)
            {
                Rect area = new Rect(GuideGap, GuideGap, Math.Max(0, chrome.ActualWidth - 2 * GuideGap),
                    Math.Max(0, chrome.ActualHeight - 2 * GuideGap));
                var topBar = GuideBounds(sourceBar);
                var bottomBar = GuideBounds(playbackBar);
                if (panel.IsEmpty)
                {
                    if (sourceBar.IsAncestorOf(target))
                        panel = topBar;
                    else if (playbackBar.IsAncestorOf(target))
                        panel = bottomBar;
                }
                var position = PlaceGuide(anchor, panel, guideCard.DesiredSize, area,
                    new[] { topBar, bottomBar, GuideBounds(cover), GuideBounds(socialRail) });
                if (!position.HasValue)
                {
                    HideGuide();
                    return true;
                }
                Canvas.SetLeft(guideCard, position.Value.X);
                Canvas.SetTop(guideCard, position.Value.Y);
            }
            else if (ViewerFocus.Within(target, Find<ScrollViewer>("MemberPane")) &&
                anchor.Top + 18 > chrome.ActualHeight - sidebar.Margin.Bottom - guideCard.DesiredSize.Height - 11)
            {
                HideGuide();
                return true;
            }

            guideSidebar.Visibility = inline ? Visibility.Visible : Visibility.Collapsed;
            guideCard.Visibility = Visibility.Visible;
            guideOutline.Width = anchor.Width;
            guideOutline.Height = anchor.Height;
            Canvas.SetLeft(guideOutline, anchor.Left);
            Canvas.SetTop(guideOutline, anchor.Top);
            guideOutline.Visibility = Visibility.Visible;
            activeGuide = topic;
            return true;
        }

        private static Point? PlaceGuide(Rect anchor, Rect panel, Size size, Rect area, Rect[] occupied)
        {
            if (size.Width > area.Width || size.Height > area.Height)
                return null;
            Rect around = panel.IsEmpty ? anchor : panel;
            double x = Math.Max(area.Left, Math.Min(anchor.Right - size.Width, area.Right - size.Width));
            double y = Math.Max(area.Top, Math.Min(anchor.Top, area.Bottom - size.Height));
            var positions = new[]
            {
                new Point(x, around.Bottom + GuideGap),
                new Point(x, around.Top - GuideGap - size.Height),
                new Point(around.Left - GuideGap - size.Width, y),
                new Point(around.Right + GuideGap, y),
                new Point(area.Left, around.Bottom + GuideGap),
                new Point(area.Left, around.Top - GuideGap - size.Height)
            };
            foreach (var position in positions)
            {
                var rectangle = new Rect(position, size);
                if (area.Contains(rectangle) && !rectangle.IntersectsWith(anchor) &&
                    occupied.All(item => !rectangle.IntersectsWith(item)))
                    return position;
            }
            return null;
        }
    }
}
