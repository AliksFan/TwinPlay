using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private static readonly WorkSocialState EmptySocialWork = new WorkSocialState();
        private const double SocialRailWidth = 48;
        private const double SocialRailRight = 12;
        private const double SocialRailTravel = SocialRailWidth + SocialRailRight;
        private static readonly Brush BiliSocialPink = SocialBrush(0xff, 0x66, 0x99);
        private static readonly Brush DouyinSocialRed = SocialBrush(0xfe, 0x2c, 0x55);
        private static readonly Brush SocialGold = SocialBrush(0xff, 0xce, 0x42);
        private static readonly Brush SocialGlass = SocialBrush(0x0a, 0x0a, 0x0b, 0xed);
        private static readonly DropShadowEffect SocialShadow = CreateSocialShadow();

        private Border socialRail, socialExtras, socialRailFeedback;
        private FrameworkElement[] socialRailDrawers;
        private readonly TranslateTransform socialRailOffset = new TranslateTransform(SocialRailTravel, 0);
        private TextBlock socialRailNotice;
        private Button socialMore, socialLike, socialComment, socialFavorite, socialShare;
        private Button socialFollow, socialCoin, socialDanmaku, socialMenuFollow, socialMenuCoin, socialMenuDanmaku;
        private Border socialFollowBadge;
        private Image socialAuthorImage;
        private string socialAvatar;
        private WorkSocialState socialRailWork;
        private bool socialRailShown, socialCompact, socialExtrasOpen;
        private int socialRailTransition;
        private double socialNoticeUntil;
        private Thickness sidebarSocialBaseMargin;

        private bool SocialExtrasOpen { get { return socialExtrasOpen; } }
        private bool ShortRailActive { get { return WorkSocialOpen || SocialExtrasOpen || SocialFollowConfirmationOpen; } }

        private static Brush SocialBrush(byte red, byte green, byte blue, byte alpha = 255)
        {
            var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
            brush.Freeze();
            return brush;
        }

        private static DropShadowEffect CreateSocialShadow()
        {
            var effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 5, ShadowDepth = 1, Opacity = .75 };
            effect.Freeze();
            return effect;
        }

        private static Path SocialGlyph(string data, double size = 23)
        {
            return new Path { Data = Geometry.Parse(data), Fill = Brushes.White, Width = size, Height = size,
                Stretch = Stretch.Uniform, Effect = SocialShadow, IsHitTestVisible = false };
        }

        private const string HeartGlyph = "M16,28 C13,26 2,18 2,10.5 C2,3 11,.6 16,7 C21,.6 30,3 30,10.5 C30,18 19,26 16,28 Z";
        private const string CommentGlyph = "F0 M16,2 C24,2 30,7 30,14 C30,20 25,25 17,29 Q15,30 15,27 L15,26 C7,26 2,21 2,14 C2,7 8,2 16,2 Z M8,14 A2,2 0 1 0 12,14 A2,2 0 1 0 8,14 Z M14,14 A2,2 0 1 0 18,14 A2,2 0 1 0 14,14 Z M20,14 A2,2 0 1 0 24,14 A2,2 0 1 0 20,14 Z";
        private const string StarGlyph = "M16,2 Q17.2,2 17.9,3.6 L21.2,10.4 28.8,11.5 Q31.3,12 29.4,14 L23.9,19.2 25.2,27 Q25.7,29.5 23.3,28.4 L16,24.6 8.7,28.4 Q6.3,29.5 6.8,27 L8.1,19.2 2.6,14 Q.7,12 3.2,11.5 L10.8,10.4 14.1,3.6 Q14.8,2 16,2 Z";
        private const string ShareGlyph = "M18,4 Q18,2 20,3 L30,12 Q32,14 30,16 L20,24 Q18,25 18,23 V19 Q8,19 3,26 Q1,28 1.4,25 Q3.5,12 18,10 Z";
        private const string DanmakuGlyph = "F0 M3,4 H29 Q31,4 31,7 V23 Q31,26 28,26 H20 L15,30 11,26 H4 Q1,26 1,23 V7 Q1,4 3,4 Z M6,9 H14 V12 H6 Z M18,9 H26 V12 H18 Z M6,17 H10 V20 H6 Z M14,17 H26 V20 H14 Z";
        private const string CoinGlyph = "F0 M16,1 A15,15 0 1 0 16,31 A15,15 0 1 0 16,1 Z M16,4 A12,12 0 1 0 16,28 A12,12 0 1 0 16,4 Z M11,9 H21 V11 H17 V14 H23 V21 H21 V16 H17 V24 H15 V16 H11 V21 H9 V14 H15 V11 H11 Z";
        private const string PersonGlyph = "M16,4 A5,5 0 1 0 16,14 A5,5 0 1 0 16,4 Z M5,25 C5,14 27,14 27,25 Q27,28 24,28 H8 Q5,28 5,25 Z";
        private const string MoreGlyph = "M2,12 A2.5,2.5 0 1 0 7,12 A2.5,2.5 0 1 0 2,12 Z M11,12 A2.5,2.5 0 1 0 16,12 A2.5,2.5 0 1 0 11,12 Z M20,12 A2.5,2.5 0 1 0 25,12 A2.5,2.5 0 1 0 20,12 Z";
        private void AttachSocialRail()
        {
            socialRail = Find<Border>("ShortInteractions");
            sidebarSocialBaseMargin = sidebar.Margin;
            socialRail.Opacity = 0;
            socialRail.IsHitTestVisible = false;
            var socialRailButtons = new StackPanel { Width = SocialRailWidth, RenderTransform = socialRailOffset };
            socialRail.Child = socialRailButtons;
            socialRailDrawers = new FrameworkElement[]
                { sidebar, morePanel, danmakuPanel, ViewingFlyout, workSocialPanel, volumeFlyout, Chat.Composer };
            socialFollow = AddSocialButton(socialRailButtons, "ShortInteractionFollow", "关注作者", PersonGlyph, () => UseSocialFollow());
            var portrait = new Grid { Width = 38, Height = 40, IsHitTestVisible = false };
            var avatar = new Grid { Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Top,
                Clip = new EllipseGeometry(new Rect(0, 0, 30, 30)) };
            portrait.Children.Add(avatar);
            avatar.Children.Add(new Border { Background = SocialGlass });
            avatar.Children.Add(SocialGlyph(PersonGlyph, 18));
            socialAuthorImage = new Image { Stretch = Stretch.UniformToFill };
            avatar.Children.Add(socialAuthorImage);
            portrait.Children.Add(new Border { Width = 30, Height = 30, BorderBrush = Brushes.White,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(15), VerticalAlignment = VerticalAlignment.Top });
            socialFollowBadge = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
                Child = SocialGlyph("M7,1 H9 V7 H15 V9 H9 V15 H7 V9 H1 V7 H7 Z", 9) };
            portrait.Children.Add(socialFollowBadge);
            socialFollow.Content = portrait;

            socialLike = AddSocialButton(socialRailButtons, "ShortLike", "点赞", HeartGlyph, async () => await ToggleWorkLike());
            socialComment = AddSocialButton(socialRailButtons, "ShortComments", "作品评论", CommentGlyph,
                () => OpenWorkSocial("comments", socialComment));
            socialFavorite = AddSocialButton(socialRailButtons, "ShortFavorite", "收藏夹", StarGlyph,
                () => OpenWorkSocial("favorite", socialFavorite));
            socialShare = AddSocialButton(socialRailButtons, "ShortInteractionCopy", "复制作品链接", ShareGlyph,
                async () => await CopySocialWork());
            socialDanmaku = AddSocialButton(socialRailButtons, "ShortInteractionDanmaku", "弹幕", DanmakuGlyph, () => UseSocialDanmaku());
            socialCoin = AddSocialButton(socialRailButtons, "ShortInteractionCoin", "投币", CoinGlyph, () => UseSocialCoin());
            socialMore = AddSocialButton(socialRailButtons, "ShortMoreInteractions", "更多互动", MoreGlyph, ToggleSocialExtras);

            var extraButtons = new StackPanel();
            socialExtras = new Border { Child = extraButtons, Background = SocialGlass, BorderBrush = SocialBrush(65, 65, 66),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(4),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, SocialTop, SocialRailRight + SocialRailWidth + 5, SocialBottom), Visibility = Visibility.Collapsed };
            Panel.SetZIndex(socialExtras, 4);
            AutomationProperties.SetName(socialExtras, "更多互动");
            AutomationProperties.SetAutomationId(socialExtras, "ShortInteractionExtras");
            chrome.Children.Add(socialExtras);
            socialMenuFollow = AddSocialButton(extraButtons, "ShortMenuFollow", "关注作者", PersonGlyph, () => UseSocialFollow(), true);
            socialMenuDanmaku = AddSocialButton(extraButtons, "ShortMenuDanmaku", "弹幕", DanmakuGlyph, () => UseSocialDanmaku(), true);
            socialMenuCoin = AddSocialButton(extraButtons, "ShortMenuCoin", "投币", CoinGlyph, () => UseSocialCoin(), true);

            socialRailNotice = new TextBlock { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap,
                FontSize = 13, MaxWidth = 210 };
            AutomationProperties.SetLiveSetting(socialRailNotice, AutomationLiveSetting.Polite);
            socialRailFeedback = new Border { Child = socialRailNotice, IsHitTestVisible = false,
                Padding = new Thickness(10, 7, 10, 7), CornerRadius = new CornerRadius(7), Background = SocialGlass,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                Margin = socialExtras.Margin, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(socialRailNotice, "ShortInteractionFeedback");
            Panel.SetZIndex(socialRailFeedback, 6);
            chrome.Children.Add(socialRailFeedback);

            chrome.SizeChanged += delegate { UpdateSocialRailLayout(); };
            chrome.LayoutUpdated += delegate { UpdateSocialRailVisibility(); };
            sidebar.IsVisibleChanged += delegate { if (sidebar.IsVisible) CloseSocialExtras(); };
            chrome.PreviewMouseDown += (sender, args) =>
            {
                var target = args.OriginalSource as DependencyObject;
                if (SocialExtrasOpen && !ViewerFocus.Within(target, socialExtras) && !ViewerFocus.Within(target, socialMore))
                    CloseSocialExtras();
            };
            AttachFollowConfirmation();
            DrawSocialIcons();
        }

        private Button AddSocialButton(Panel parent, string id, string label, string glyph, Action click, bool menu = false)
        {
            var icon = SocialGlyph(glyph, menu ? 16 : glyph == MoreGlyph ? 18 : 23);
            var caption = new TextBlock { Text = label, FontSize = menu ? 13 : 11,
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Effect = menu ? null : SocialShadow,
                Margin = menu ? new Thickness(8, 0, 0, 0) : new Thickness(0, 1, 0, 0),
                Visibility = menu ? Visibility.Visible : Visibility.Collapsed };
            var content = new StackPanel { Orientation = menu ? Orientation.Horizontal : Orientation.Vertical, IsHitTestVisible = false };
            content.Children.Add(icon);
            content.Children.Add(caption);
            var button = new Button { Style = (Style)mainWindow.FindResource("CinemaButton"), Content = content,
                Focusable = false, IsTabStop = false, MinWidth = 0, MinHeight = 0, Height = 42,
                Padding = menu ? new Thickness(8, 0, 8, 0) : new Thickness(0),
                HorizontalContentAlignment = menu ? HorizontalAlignment.Left : HorizontalAlignment.Center };
            mainWindow.RegisterName(id, button);
            AutomationProperties.SetAutomationId(button, id);
            SetRailButtonName(button, label);
            button.Click += delegate { click(); };
            parent.Children.Add(button);
            return button;
        }

        private static void SetRailButtonName(Button button, string name)
        {
            AutomationProperties.SetName(button, name);
            button.ToolTip = name;
        }

        private void UpdatePlatformInteractionButton()
        {
            UpdateSocialRailLayout();
            UpdateSourceTitleVisibility(web != null && web.Settings);
            UpdateWorkSocial();
        }

        private void UpdateSocialRailLayout()
        {
            if (socialRail == null)
                return;
            bool available = WorkSocialAvailable;
            var margin = sidebarSocialBaseMargin;
            if (available)
                margin.Right += SocialRailWidth + 4;
            sidebar.Margin = margin;
            var compact = chrome.ActualWidth < 660 || chrome.ActualHeight < 490;
            if (!available || compact != socialCompact)
                CloseSocialExtras();
            socialCompact = compact;
            socialMore.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            socialFollow.Visibility = socialDanmaku.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            socialCoin.Visibility = !compact && web != null ? Visibility.Visible : Visibility.Collapsed;
            socialMenuCoin.Visibility = web != null ? Visibility.Visible : Visibility.Collapsed;
            if (!available)
            {
                if (socialRail.Visibility != Visibility.Collapsed)
                {
                    SetSocialRailVisible(false, animate: false);
                    socialRail.Visibility = Visibility.Collapsed;
                }
            }
            else if (socialRail.Visibility == Visibility.Collapsed)
                socialRail.Visibility = Visibility.Hidden;
            if (!available || PlaybackState.Now >= socialNoticeUntil)
                socialRailFeedback.Visibility = Visibility.Collapsed;
            DrawSocialIcons();
        }

        private void UpdateSocialRailVisibility(bool animate = true)
        {
            if (socialRail == null || socialRail.Visibility == Visibility.Collapsed)
                return;
            SetSocialRailVisible(controlsVisible && !SocialRailOverlapsDrawer(), animate);
        }

        private bool SocialRailOverlapsDrawer()
        {
            // The rail's outer border stays at its resting position during the slide.
            var bounds = socialRail.TransformToAncestor(chrome).TransformBounds(new Rect(socialRail.RenderSize));
            foreach (var drawer in socialRailDrawers)
            {
                if (!drawer.IsVisible)
                    continue;
                var intersection = Rect.Intersect(bounds, drawer.TransformToAncestor(chrome)
                    .TransformBounds(new Rect(drawer.RenderSize)));
                if (intersection.Width > 0 && intersection.Height > 0)
                    return true;
            }
            return false;
        }

        private void SetSocialRailVisible(bool visible, bool animate)
        {
            if (socialRailShown == visible && animate)
                return;
            socialRailShown = visible;
            int transition = ++socialRailTransition;
            socialRail.IsHitTestVisible = visible;
            if (visible)
                socialRail.Visibility = Visibility.Visible;
            else
                socialRailFeedback.Visibility = Visibility.Collapsed;
            MoveControlBar(socialRail, socialRailOffset, TranslateTransform.XProperty, SocialRailTravel, visible, animate, () =>
            {
                if (transition == socialRailTransition && !socialRailShown)
                    socialRail.Visibility = Visibility.Hidden;
            });
            if (!visible && !animate)
                socialRail.Visibility = Visibility.Hidden;
        }

        private void ToggleSocialExtras()
        {
            if (SocialExtrasOpen)
            {
                CloseSocialExtras();
                return;
            }
            DismissPanels();
            socialRailFeedback.Visibility = Visibility.Collapsed;
            socialExtrasOpen = true;
            socialExtras.Visibility = Visibility.Visible;
            SetRailButtonName(socialMore, "收起更多互动");
        }

        private void CloseSocialExtras()
        {
            if (!socialExtrasOpen)
                return;
            socialExtrasOpen = false;
            socialExtras.Visibility = Visibility.Collapsed;
            SetRailButtonName(socialMore, "更多互动");
        }

        private void ResetSocialRailWork()
        {
            CloseSocialExtras();
            socialRailWork = null;
            socialRailFeedback.Visibility = Visibility.Collapsed;
        }

        private void ReadSocialRailWork(WorkSocialState result)
        {
            socialRailWork = result.Outcome == "mismatch" ? null : result;
        }

        private void DrawSocialIcons()
        {
            if (socialLike == null)
                return;
            var work = socialRailWork ?? EmptySocialWork;
            Brush color = web != null ? BiliSocialPink : DouyinSocialRed;
            socialLike.IsEnabled = !likeInProgress;
            SetSocialIcon(socialLike, workLiked == true, color, workLiked == true ? "取消点赞" : "点赞", work.Likes);
            SetSocialIcon(socialFavorite, workFavorited == true, SocialGold, workFavorited == true ? "管理收藏夹" : "收藏夹", work.Favorites);
            SetSocialIcon(socialComment, false, Brushes.White, "作品评论", work.Comments);
            SetSocialIcon(socialShare, false, Brushes.White, "复制作品链接", work.Shares);
            SetSocialIcon(socialDanmaku, false, Brushes.White, "弹幕", work.Danmaku);
            SetSocialIcon(socialCoin, false, Brushes.White, "投币", work.Coins);
            var following = work.Following;
            string followLabel = following == true ? "已关注" : "关注作者";
            SetRailButtonName(socialFollow, followLabel);
            ((TextBlock)((StackPanel)socialMenuFollow.Content).Children[1]).Text = followLabel;
            SetRailButtonName(socialMenuFollow, followLabel);
            SetSocialMenuCount(socialMenuDanmaku, "弹幕", work.Danmaku);
            SetSocialMenuCount(socialMenuCoin, "投币", work.Coins);
            socialFollowBadge.Background = color;
            socialFollowBadge.Visibility = following == false ? Visibility.Visible : Visibility.Collapsed;
            UpdateSocialAvatar(work.AuthorAvatar);
        }

        private void SetSocialIcon(Button button, bool selected, Brush color, string name, long? count)
        {
            var panel = (StackPanel)button.Content;
            ((Path)panel.Children[0]).Fill = selected ? color : Brushes.White;
            var caption = (TextBlock)panel.Children[1];
            bool hasCount = IsShortVideo && count >= 0;
            caption.Visibility = hasCount ? Visibility.Visible : Visibility.Collapsed;
            caption.Text = hasCount ? FormatSocialCount(count.Value) : "";
            SetRailButtonName(button, name);
            AutomationProperties.SetItemStatus(button, hasCount ? count.Value.ToString(CultureInfo.InvariantCulture) :
                selected ? "已选中" : "");
        }

        private void SetSocialMenuCount(Button button, string name, long? count)
        {
            string label = IsShortVideo && count >= 0 ? name + "  " + FormatSocialCount(count.Value) : name;
            ((TextBlock)((StackPanel)button.Content).Children[1]).Text = label;
        }

        private static string FormatSocialCount(long count)
        {
            return count < 10000 ? count.ToString(CultureInfo.InvariantCulture) :
                (count / 10000d).ToString("0.#", CultureInfo.InvariantCulture) + "万";
        }

        private void UpdateSocialAvatar(string url)
        {
            if (socialAvatar == url)
                return;
            socialAvatar = url;
            socialAuthorImage.Source = null;
            Uri image;
            if (!Uri.TryCreate(url, UriKind.Absolute, out image) || image.Scheme != Uri.UriSchemeHttps ||
                !image.IsDefaultPort || image.UserInfo.Length != 0 ||
                !(web != null ? image.Host.EndsWith(".hdslb.com", StringComparison.Ordinal) :
                    image.Host.EndsWith(".douyinpic.com", StringComparison.Ordinal) ||
                    image.Host.EndsWith(".douyin.com", StringComparison.Ordinal) ||
                    image.Host.EndsWith(".byteimg.com", StringComparison.Ordinal)))
                return;
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.DecodePixelWidth = 60;
                bitmap.UriSource = image;
                bitmap.EndInit();
                socialAuthorImage.Source = bitmap;
            }
            catch (System.IO.IOException) { }
            catch (NotSupportedException) { }
            catch (ArgumentException) { }
        }

        private void ShowSocialRailFeedback(string message)
        {
            if (!socialRailShown || !WorkSocialAvailable)
                return;
            socialRailNotice.Text = message;
            AutomationProperties.SetName(socialRailNotice, message);
            socialRailFeedback.Visibility = Visibility.Visible;
            socialNoticeUntil = PlaybackState.Now + 4;
        }

        private void UseSocialCoin()
        {
            CloseSocialExtras();
            if (CanUseSocialAccount())
                OpenWorkSocial("coin", socialCoin);
        }

        private void UseSocialDanmaku()
        {
            CloseSocialExtras();
            if (web != null)
            {
                DismissPanels();
                OpenDanmaku();
            }
            else
                OpenWorkSocial("danmaku", socialDanmaku);
        }

        private async System.Threading.Tasks.Task CopySocialWork()
        {
            if (!WorkSocialAvailable)
                return;
            CloseSocialExtras();
            string url = douyinWork == null ? null : douyinWork.Url;
            var episode = source;
            if (web != null && episode != null)
            {
                if (!episode.IsBangumi || episode.EpisodeId > 0)
                    url = episode.Url;
                else
                {
                    var generation = mediaGeneration;
                    var revision = workSocialRevision;
                    var browser = web;
                    var details = await browser.ReadInteractionsAsync();
                    if (generation != mediaGeneration || revision != workSocialRevision ||
                        browser != web || !ReferenceEquals(episode, source))
                        return;
                    url = details == null ? null : details.ShareUrl;
                }
            }
            if (url == null)
            {
                ShowSocialRailFeedback("当前作品链接暂不可用。");
                return;
            }
            try
            {
                Clipboard.SetText(url);
                ShowSocialRailFeedback("已复制作品链接。");
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                ShowSocialRailFeedback("复制暂不可用。");
            }
        }
    }
}
