using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private static readonly double[] PlaybackRates = { 0.5, 0.75, 1, 1.25, 1.5, 1.75, 2 };
        private static readonly Brush SwitchOff = new SolidColorBrush(Color.FromRgb(80, 91, 92));
        private static readonly Brush SwitchOnThumb = new SolidColorBrush(Color.FromRgb(29, 48, 40));
        private StackPanel settingsHome, settingsOptions, introPage, offsetPage, biliSettingsGroup;
        private ScrollViewer settingsScroll;
        private TextBlock settingsTitle, rateValue, skipValue, offsetValue, subtitleValue, danmakuValue, introValidation;
        private Button backMore, closeMore, rateButton, autoAdvance, skipSettings, subtitles, offsetSettings, saveIntro, accountButton;
        private Border autoAdvanceTrack;
        private Ellipse autoAdvanceThumb;
        private TextBox introDuration;
        private StackPanel settingsPage;
        private Button settingsFrom;

        private void InitializeSettings()
        {
            settingsHome = Find<StackPanel>("SettingsHome");
            settingsOptions = Find<StackPanel>("SettingsOptions");
            introPage = Find<StackPanel>("IntroSettingsPage");
            offsetPage = Find<StackPanel>("CalibrationBar");
            biliSettingsGroup = Find<StackPanel>("BiliSettingsGroup");
            settingsPage = settingsHome;
            settingsScroll = Find<ScrollViewer>("SettingsScroll");
            settingsTitle = Find<TextBlock>("SettingsTitle");
            backMore = Find<Button>("BackMore");
            closeMore = Find<Button>("CloseMore");
            rateButton = Find<Button>("PlaybackRate");
            autoAdvance = Find<Button>("AutoAdvance");
            autoAdvanceTrack = Find<Border>("AutoAdvanceTrack");
            autoAdvanceThumb = Find<Ellipse>("AutoAdvanceThumb");
            skipSettings = Find<Button>("SkipSettings");
            subtitles = Find<Button>("Subtitles");
            accountButton = Find<Button>("RoomLogin");
            offsetSettings = Find<Button>("OffsetSettings");
            saveIntro = Find<Button>("SaveIntroDuration");
            introDuration = Find<TextBox>("IntroDuration");
            rateValue = Find<TextBlock>("PlaybackRateValue");
            skipValue = Find<TextBlock>("SkipSettingsValue");
            offsetValue = Find<TextBlock>("OffsetSettingsValue");
            subtitleValue = Find<TextBlock>("SubtitlesValue");
            danmakuValue = Find<TextBlock>("DanmakuValue");
            introValidation = Find<TextBlock>("IntroValidation");

            moreButton.Click += delegate { ToggleMore(); };
            closeMore.Click += delegate { CloseMore(moreButton); };
            backMore.Click += delegate { BackOrCloseSettings(); };
            rateButton.Click += delegate { OpenRateSettings(); };
            autoAdvance.Click += delegate { RequestRoomControl(PlaybackAction.SetAutoAdvance, state.AutoAdvance ? 0 : 1); };
            skipSettings.Click += delegate { OpenIntroSettings(); };
            saveIntro.Click += delegate { SaveIntroSettings(); };
            introDuration.KeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Key == Key.Enter && saveIntro.IsVisible)
                {
                    SaveIntroSettings();
                    args.Handled = true;
                }
            };
            subtitles.Click += delegate { OpenSubtitleSettings(); };
            offsetSettings.Click += delegate
            {
                ResetOffsetInput();
                ShowSettingsPage(offsetPage, "个人偏移", offsetSettings, offsetInput);
                offsetInput.SelectAll();
            };
            InitializeChatSettings();
        }

        private void ToggleMore(Control focus = null)
        {
            if (morePanel.IsVisible)
            {
                CloseMore(moreButton);
                return;
            }
            CloseDanmaku();
            Chat.HideComposer();
            sidebar.Visibility = Visibility.Collapsed;
            CloseVolumeFlyout();
            morePanel.Visibility = Visibility.Visible;
            ShowSettingsHome(focus ?? closeMore);
        }

        private void CloseMore(Control focus = null)
        {
            if (!morePanel.IsVisible)
                return;
            morePanel.Visibility = Visibility.Collapsed;
            ShowSettingsHome();
            if (focus != null)
                focus.Focus();
            ShowPlaybackControls();
        }

        private void BackOrCloseSettings()
        {
            if (settingsPage == settingsHome)
                CloseMore(moreButton);
            else
                ShowSettingsHome(settingsFrom != null && settingsFrom.IsEnabled && settingsFrom.Visibility == Visibility.Visible
                    ? settingsFrom : closeMore);
        }

        private void ShowSettingsHome(Control focus = null)
        {
            ShowSettingsPage(settingsHome, "观看设置", null, focus);
            settingsOptions.Children.Clear();
        }

        private void ShowSettingsPage(StackPanel page, string title, Button from, Control focus = null)
        {
            if (settingsPage != page)
                settingsPage.Visibility = Visibility.Collapsed;
            settingsPage = page;
            Chat.SetPreview(page == chatSettingsPage);
            settingsFrom = from;
            settingsTitle.Text = title;
            backMore.Visibility = from == null ? Visibility.Collapsed : Visibility.Visible;
            page.Visibility = Visibility.Visible;
            settingsScroll.ScrollToTop();
            status.Visibility = page == offsetPage || page == settingsOptions && from == subtitles
                ? Visibility.Visible : Visibility.Collapsed;
            if (focus != null)
                focus.Focus();
        }

        private void OpenSettingsOptions(string title, Button from)
        {
            ShowSettingsPage(settingsOptions, title, from, backMore);
        }

        private void AddSettingsOption(string text, Action select, bool selected = false, string automationId = null)
        {
            if (select == null)
            {
                var label = new TextBlock
                {
                    Text = text, Margin = new Thickness(8, 5, 8, 5), TextWrapping = TextWrapping.Wrap
                };
                if (automationId != null)
                    AutomationProperties.SetAutomationId(label, automationId);
                settingsOptions.Children.Add(label);
                return;
            }

            var button = new Button
            {
                Style = (Style)mainWindow.FindResource("SettingsRow"), Content = new TextBlock
                {
                    Text = selected ? text + "　✓" : text, TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            if (selected)
                button.Background = (Brush)mainWindow.FindResource("SettingsSelected");
            AutomationProperties.SetName(button, text);
            if (selected)
                AutomationProperties.SetItemStatus(button, "当前选项");
            if (automationId != null)
                AutomationProperties.SetAutomationId(button, automationId);
            button.Click += delegate
            {
                BackOrCloseSettings();
                select();
            };
            settingsOptions.Children.Add(button);
        }

        private static string RateLabel(double rate) { return rate.ToString("0.##", CultureInfo.InvariantCulture) + "×"; }

        private void OpenRateSettings()
        {
            settingsOptions.Children.Clear();
            foreach (double rate in PlaybackRates)
                AddSettingsOption(RateLabel(rate), () => RequestRoomControl(PlaybackAction.SetRate, rate), rate == state.Rate);
            OpenSettingsOptions("播放倍速", rateButton);
        }

        private void OpenIntroSettings()
        {
            introDuration.Text = state.SkipIntroSeconds.ToString(CultureInfo.InvariantCulture);
            introValidation.Text = "";
            UpdateIntroAccess();
            ShowSettingsPage(introPage, "跳片头时长", skipSettings, introDuration);
            introDuration.SelectAll();
        }

        private void UpdateIntroAccess()
        {
            bool allowed = canControl && !holdingForSolo;
            introDuration.IsReadOnly = !allowed;
            saveIntro.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
            if (!allowed)
            {
                introValidation.Text = "房主和授权成员可以修改。";
                introValidation.Foreground = mainWindow.Foreground;
            }
            else if (introValidation.Text == "房主和授权成员可以修改。")
                introValidation.Text = "";
        }

        private void SaveIntroSettings()
        {
            int seconds;
            if (!canControl || holdingForSolo)
                return;
            if (int.TryParse(introDuration.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds) &&
                PlaybackState.IsValidSkipIntroSeconds(seconds))
            {
                RequestRoomControl(PlaybackAction.SetSkipIntroSeconds, seconds);
                BackOrCloseSettings();
            }
            else
            {
                introValidation.Foreground = Brushes.LightPink;
                introValidation.Text = "请输入 0 至 3600 的整数。";
                introDuration.Focus();
                introDuration.SelectAll();
            }
        }

        public void ShowBilibiliIdentity(BilibiliAccountStatus identity, Action manage, bool open)
        {
            if (open)
            {
                settingsOptions.Children.Clear();
                AddSettingsOption("UID " + identity.Uid, null, automationId: "BilibiliAccountUid");
                AddSettingsOption("前往 B 站切换账号或退出", manage, automationId: "ManageBilibiliAccount");
                OpenSettingsOptions(identity.Nickname, accountButton);
            }
            else if (settingsFrom == accountButton)
            {
                if (identity == null)
                    ShowSettingsHome(accountButton);
                else
                {
                    settingsTitle.Text = identity.Nickname;
                    ((TextBlock)settingsOptions.Children[0]).Text = "UID " + identity.Uid;
                }
            }
        }

        private void UpdateSettings(bool media)
        {
            bool sharedControls = state != null && !holdingForSolo;
            rateButton.IsEnabled = autoAdvance.IsEnabled = sharedControls && canControl;
            skipSettings.IsEnabled = sharedControls;
            string rate = RateLabel(state == null ? 1 : state.Rate);
            if (rateValue.Text != rate)
            {
                rateValue.Text = rate;
                AutomationProperties.SetName(rateButton, "播放倍速 " + rate);
            }
            string skip = state == null ? "—" : state.SkipIntroSeconds.ToString(CultureInfo.InvariantCulture) + " 秒";
            if (skipValue.Text != skip)
            {
                skipValue.Text = skip;
                AutomationProperties.SetName(skipSettings, "跳片头时长 " + skip);
            }

            bool advances = state != null && state.AutoAdvance;
            autoAdvanceTrack.Background = advances ? (Brush)mainWindow.FindResource("CinemaAccent") : SwitchOff;
            autoAdvanceThumb.Fill = advances ? SwitchOnThumb : Brushes.White;
            autoAdvanceThumb.HorizontalAlignment = advances ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            AutomationProperties.SetName(autoAdvance, advances ? "自动连播 · 开" : "自动连播 · 关");

            bool offsetAvailable = inRoom && source != null && !holdingForSolo;
            offsetSettings.IsEnabled = offsetAvailable;
            offsetSettings.ToolTip = offsetAvailable ? null : "加入房间并选择本机片源后可以调整。";
            offsetValue.Text = offsetAvailable ? SignedOffset(PersonalOffset) + " 秒" : "—";
            subtitles.IsEnabled = media && (player != null || web != null);
            subtitleValue.Text = subtitles.IsEnabled ? CurrentSubtitleLabel() : "—";
            bool biliSource = source != null && source.IsWeb;
            biliSettingsGroup.Visibility = biliSource ? Visibility.Visible : Visibility.Collapsed;
            danmakuValue.Text = danmakuObserved.HasValue ? (danmakuObserved.Value ? "开启" : "关闭") : "—";
            if (settingsPage == introPage)
                UpdateIntroAccess();
            else if (settingsPage == offsetPage && !offsetAvailable ||
                settingsFrom == subtitles && !subtitles.IsEnabled ||
                settingsFrom == rateButton && !rateButton.IsEnabled ||
                settingsFrom == accountButton && !biliSource)
                ShowSettingsHome(closeMore);
        }
    }
}
