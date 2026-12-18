using System;
using System.Globalization;
using System.Linq;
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
        private TextBlock settingsTitle, playbackSettingsTitle, rateValue, skipValue, offsetValue, subtitleValue, danmakuValue, introValidation;
        private Button backMore, closeMore, rateButton, autoAdvance, skipSettings, subtitles, offsetSettings, saveIntro;
        private Border autoAdvanceTrack;
        private Ellipse autoAdvanceThumb;
        private TextBox introDuration;
        private TextBlock manualOffsetReason;
        private double settingsPanelWidth;
        private StackPanel settingsPage;
        private Button settingsFrom;
        private double settingsHomeScroll, settingsClosedScroll;

        private void InitializeSettings()
        {
            settingsPanelWidth = morePanel.Width;
            settingsHome = Find<StackPanel>("SettingsHome");
            settingsOptions = Find<StackPanel>("SettingsOptions");
            introPage = Find<StackPanel>("IntroSettingsPage");
            offsetPage = Find<StackPanel>("CalibrationBar");
            biliSettingsGroup = Find<StackPanel>("BiliSettingsGroup");
            settingsPage = settingsHome;
            settingsScroll = Find<ScrollViewer>("SettingsScroll");
            settingsTitle = Find<TextBlock>("SettingsTitle");
            playbackSettingsTitle = Find<TextBlock>("PlaybackSettingsTitle");
            backMore = Find<Button>("BackMore");
            closeMore = Find<Button>("CloseMore");
            rateButton = Find<Button>("PlaybackRate");
            autoAdvance = Find<Button>("AutoAdvance");
            autoAdvanceTrack = Find<Border>("AutoAdvanceTrack");
            autoAdvanceThumb = Find<Ellipse>("AutoAdvanceThumb");
            skipSettings = Find<Button>("SkipSettings");
            subtitles = Find<Button>("Subtitles");
            offsetSettings = Find<Button>("OffsetSettings");
            saveIntro = Find<Button>("SaveIntroDuration");
            introDuration = Find<TextBox>("IntroDuration");
            rateValue = Find<TextBlock>("PlaybackRateValue");
            skipValue = Find<TextBlock>("SkipSettingsValue");
            offsetValue = Find<TextBlock>("OffsetSettingsValue");
            manualOffsetReason = Find<TextBlock>("ManualOffsetReason");
            subtitleValue = Find<TextBlock>("SubtitlesValue");
            danmakuValue = Find<TextBlock>("DanmakuValue");
            introValidation = Find<TextBlock>("IntroValidation");

            moreButton.Click += delegate { ToggleMore(); };
            closeMore.Click += delegate { CloseMore(); };
            backMore.Click += delegate { BackOrCloseSettings(); };
            rateButton.Click += delegate { OpenRateSettings(); };
            autoAdvance.Click += delegate
            {
                if (autoAdvance.IsEnabled)
                    RequestRoomControl(PlaybackAction.SetAutoAdvance, state.AutoAdvance ? 0 : 1);
            };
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
                ShowSettingsPage(offsetPage, "对齐我的画面", offsetSettings,
                    ManualOffsetUnavailable == null ? offsetInput : null);
                offsetInput.SelectAll();
            };
            InitializeAudioTracks();
            InitializeChatSettings();
            InitializeShortcuts();
        }

        private void ToggleMore()
        {
            if (morePanel.IsVisible)
            {
                CloseMore();
                return;
            }
            CloseViewingFlyout();
            CloseDanmaku();
            Chat.HideComposer();
            sidebar.Visibility = Visibility.Collapsed;
            CloseVolumeFlyout();
            morePanel.Visibility = Visibility.Visible;
            Chat.SetPreview(settingsPage == chatSettingsPage);
            RestoreSettingsScroll(settingsClosedScroll);
            UpdateAudioTracks();
        }

        private void CloseMore()
        {
            if (!morePanel.IsVisible)
                return;
            var focused = Keyboard.FocusedElement as DependencyObject;
            if (ViewerFocus.IsEditor(focused) && ViewerFocus.Within(focused, settingsPage))
                ViewerFocus.ReturnToSurface(focused);
            if (listeningSlot != null)
                SelectShortcutSlot(null);
            settingsClosedScroll = settingsScroll.VerticalOffset;
            Chat.SetPreview(false);
            morePanel.Visibility = Visibility.Collapsed;
            ShowPlaybackControls();
        }

        private void BackOrCloseSettings()
        {
            if (settingsPage == settingsHome)
                CloseMore();
            else
                ShowSettingsHome();
        }

        private void ShowSettingsHome()
        {
            ShowSettingsPage(settingsHome, "观看设置", null);
            settingsOptions.Children.Clear();
            settingsClosedScroll = settingsHomeScroll;
            RestoreSettingsScroll(settingsHomeScroll);
        }

        private void RestoreSettingsScroll(double position)
        {
            if (!morePanel.IsVisible)
                return;
            var page = settingsPage;
            settingsScroll.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (morePanel.IsVisible && settingsPage == page)
                    settingsScroll.ScrollToVerticalOffset(position);
            }));
        }

        private void ShowSettingsPage(StackPanel page, string title, Button from, TextBox editor = null)
        {
            var focused = Keyboard.FocusedElement as DependencyObject;
            if (settingsPage != page && ViewerFocus.IsEditor(focused) && ViewerFocus.Within(focused, settingsPage))
                ViewerFocus.ReturnToSurface(focused);
            bool changedPage = settingsPage != page;
            if (changedPage)
            {
                if (settingsPage == settingsHome)
                    settingsHomeScroll = settingsScroll.VerticalOffset;
                settingsPage.Visibility = Visibility.Collapsed;
            }
            if (settingsPage == shortcutPage && page != shortcutPage && listeningSlot != null)
                SelectShortcutSlot(null);
            settingsPage = page;
            Chat.SetPreview(page == chatSettingsPage);
            if (page != chatSettingsPage)
                morePanel.Width = page == shortcutPage ? 386 : settingsPanelWidth;
            settingsFrom = from;
            settingsTitle.Text = title;
            backMore.Visibility = from == null ? Visibility.Collapsed : Visibility.Visible;
            page.Visibility = Visibility.Visible;
            shortcutStatus.Visibility = page == shortcutPage ? Visibility.Visible : Visibility.Collapsed;
            if (changedPage)
                settingsScroll.ScrollToTop();
            status.Visibility = page == offsetPage || page == settingsOptions && from == subtitles
                ? Visibility.Visible : Visibility.Collapsed;
            if (editor != null && !editor.IsReadOnly)
                editor.Focus();
        }

        private void OpenSettingsOptions(string title, Button from)
        {
            ShowSettingsPage(settingsOptions, title, from);
        }

        private void AddSettingsOption(string text, Action select, bool selected = false, string automationId = null,
            bool stayOpen = false, bool updateSelection = true)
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
                if (!stayOpen)
                    BackOrCloseSettings();
                select();
                if (stayOpen && updateSelection)
                    foreach (var choice in settingsOptions.Children.OfType<Button>())
                    {
                        bool active = choice == button;
                        ((TextBlock)choice.Content).Text = AutomationProperties.GetName(choice) + (active ? "　✓" : "");
                        if (active)
                            choice.Background = (Brush)mainWindow.FindResource("SettingsSelected");
                        else
                            choice.ClearValue(Control.BackgroundProperty);
                        AutomationProperties.SetItemStatus(choice, active ? "当前选项" : "");
                    }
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

        private void UpdateSkipSetting()
        {
            var keys = ShortcutKeys(PlayerShortcut.SkipIntro);
            var durationLabel = state == null ? "—" : state.SkipIntroSeconds.ToString(CultureInfo.InvariantCulture) + " 秒";
            var label = (keys.Length == 0 ? "未绑定" : keys) + " · " + durationLabel;
            if (skipValue.Text == label)
                return;
            skipValue.Text = label;
            AutomationProperties.SetName(skipSettings, "跳片头时长 " + label);
        }

        private void UpdateSettings(bool media)
        {
            playbackSettingsTitle.Text = inRoom ? "全房播放" : "播放";
            bool sharedControls = state != null && !holdingForSolo;
            rateButton.IsEnabled = sharedControls && canControl && (!IsShortVideo || duration > 0);
            autoAdvance.IsEnabled = sharedControls && canControl && !IsShortVideo && (!inRoom || roomHost);
            skipSettings.IsEnabled = sharedControls && canControl && !IsShortVideo;
            rateButton.Visibility = rateButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            autoAdvance.Visibility = autoAdvance.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            skipSettings.Visibility = skipSettings.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            playbackSettingsTitle.Visibility = rateButton.IsEnabled || autoAdvance.IsEnabled || skipSettings.IsEnabled
                ? Visibility.Visible : Visibility.Collapsed;
            string rate = RateLabel(state == null ? 1 : state.Rate);
            if (rateValue.Text != rate)
            {
                rateValue.Text = rate;
                AutomationProperties.SetName(rateButton, "播放倍速 " + rate);
            }
            UpdateSkipSetting();

            bool advances = state != null && state.AutoAdvance;
            autoAdvanceTrack.Background = advances ? (Brush)mainWindow.FindResource("CinemaAccent") : SwitchOff;
            autoAdvanceThumb.Fill = advances ? SwitchOnThumb : Brushes.White;
            autoAdvanceThumb.HorizontalAlignment = advances ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            AutomationProperties.SetName(autoAdvance, advances ? "自动连播 · 开" : "自动连播 · 关");

            string offsetReason = ManualOffsetUnavailable;
            bool offsetAvailable = offsetReason == null;
            bool showOffset = inRoom && !IsShortVideo && !holdingForSolo;
            offsetSettings.Visibility = showOffset ? Visibility.Visible : Visibility.Collapsed;
            offsetInput.IsEnabled = applyOffset.IsEnabled = resetOffset.IsEnabled = offsetAvailable;
            Find<StackPanel>("ManualOffsetActions").Visibility = offsetAvailable ? Visibility.Visible : Visibility.Collapsed;
            offsetValue.Text = offsetAvailable ? SignedOffset(PersonalOffset) + " 秒" :
                !inRoom ? "加入房间后可用" : "暂不可用";
            if (manualOffsetReason.Text != (offsetReason ?? ""))
            {
                manualOffsetReason.Text = offsetReason ?? "";
                manualOffsetReason.Visibility = offsetAvailable ? Visibility.Collapsed : Visibility.Visible;
            }
            UpdateAudioTracks();
            subtitles.IsEnabled = media && (player != null || web != null);
            subtitles.Visibility = subtitles.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            subtitleValue.Text = subtitles.IsEnabled ? CurrentSubtitleLabel() : "—";
            bool biliSource = source != null && source.IsWeb;
            biliSettingsGroup.Visibility = biliSource ? Visibility.Visible : Visibility.Collapsed;
            danmakuValue.Text = danmakuObserved.HasValue ? (danmakuObserved.Value ? "开启" : "关闭") : "—";
            if (settingsPage == introPage && skipSettings.IsEnabled)
                UpdateIntroAccess();
            else if (settingsFrom != null && settingsFrom.Visibility != Visibility.Visible)
                ShowSettingsHome();
        }
    }
}
