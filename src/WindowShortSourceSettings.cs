using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private readonly Dictionary<ShortSource, CheckBox> sourceChoices = new Dictionary<ShortSource, CheckBox>();
        private StackPanel sourceSettings, sourceOptions;
        private Button startFromSources;
        private string shortSourceNotice;
        private bool retryShortSource;
        private TextBlock douyinSourceStatus, bilibiliSourceStatus, sourceSummary;
        private bool updatingSourceChoices;

        private void ShowShortSourceSettings()
        {
            if (sourceSettings == null)
            {
                sourceSettings = player.CreateViewingFlyout("我的来源", "CloseShortSources", showTitle: true);
                var footer = new DockPanel { Margin = new Thickness(4, 4, 4, 5) };
                startFromSources = new Button
                {
                    Style = (Style)window.FindResource("PlayerButton"), VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetAutomationId(startFromSources, "StartShortFromSources");
                startFromSources.Click += delegate { StartManualShort(); };
                DockPanel.SetDock(startFromSources, Dock.Right);
                footer.Children.Add(startFromSources);
                sourceSummary = new TextBlock
                {
                    FontSize = 12, Foreground = Muted, Margin = new Thickness(4, 0, 8, 0),
                    TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetAutomationId(sourceSummary, "ShortSourceSummary");
                AutomationProperties.SetLiveSetting(sourceSummary, AutomationLiveSetting.Polite);
                footer.Children.Add(sourceSummary);
                sourceSettings.Children.Add(footer);
                sourceOptions = new StackPanel();
                player.SetGuideSourceChoices(sourceOptions);
                sourceSettings.Children.Add(new ScrollViewer
                {
                    Content = sourceOptions, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = 215
                });
                sourceSettings.IsVisibleChanged += delegate { RefreshShortSourceNotice(); };
                douyinSourceStatus = AddShortSourceHeading("抖音", "DouyinSourcesStatus");
                AddShortOption(ShortSource.DouyinRecommended, "抖音", "推荐");
                AddShortOption(ShortSource.DouyinFollowing, "抖音", "关注");
                AddShortOption(ShortSource.DouyinFeatured, "抖音", "精选");
                AddShortOption(ShortSource.DouyinNearby, "抖音", "同城");
                AddShortSourceDivider();
                bilibiliSourceStatus = AddShortSourceHeading("B 站", "BilibiliSourcesStatus");
                AddShortOption(ShortSource.BilibiliRecommended, "B 站", "推荐");
                AddShortSourceDivider();
                bilibiliAccount.Changed += RefreshShortSourceSettings;
                douyinAccount.Changed += RefreshShortSourceSettings;
            }
            RefreshShortSourceSettings();
            player.ToggleViewingFlyout(sourceSettings, Get<Button>("ShowShortSources"));
        }

        private TextBlock AddShortSourceHeading(string platform, string statusId)
        {
            var row = new DockPanel { Margin = new Thickness(8, 4, 8, 2) };
            var status = new TextBlock { FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(status, statusId);
            DockPanel.SetDock(status, Dock.Right);
            row.Children.Add(status);
            var name = new TextBlock { Text = platform, FontSize = 13, FontWeight = FontWeights.SemiBold };
            AutomationProperties.SetHeadingLevel(name, AutomationHeadingLevel.Level2);
            row.Children.Add(name);
            sourceOptions.Children.Add(row);
            return status;
        }

        private void AddShortSourceDivider()
        {
            sourceOptions.Children.Add(new Border
            {
                Height = 1, Background = (System.Windows.Media.Brush)window.FindResource("Line"),
                Margin = new Thickness(4, 4, 4, 2)
            });
        }

        private void AddShortOption(ShortSource source, string platform, string label)
        {
            var toggle = new CheckBox
            {
                Content = label, Style = (Style)window.FindResource("ShortSourceChoice"),
                Tag = source == ShortSource.DouyinNearby ? "Unsupported" : null
            };
            AutomationProperties.SetAutomationId(toggle, "ShortSource" + source);
            AutomationProperties.SetName(toggle, platform + " · " + label);
            sourceOptions.Children.Add(toggle);
            sourceChoices.Add(source, toggle);
            RoutedEventHandler save = delegate
            {
                if (updatingSourceChoices || !toggle.IsEnabled)
                    return;
                if (!shortSources.Set(source, toggle.IsChecked == true))
                    ShowFeedback("来源选择无法保存，当前窗口仍会使用本次选择。", true);
                player.CompleteGuide(GuideTopic.ShortSources);
                SetShortSourceNotice(null);
                RefreshShortSourceSettings();
                CancelShortForProfileChange();
                WithdrawShortPick();
                ConsiderShortReservation();
            };
            toggle.Checked += save;
            toggle.Unchecked += save;
        }

        private void RefreshShortSourceSettings()
        {
            var douyin = douyinAccount.Status;
            var bili = bilibiliAccount.Status;
            douyinSourceStatus.Text = ShortSourceAccountLabel(douyin, "推荐、关注需登录");
            bilibiliSourceStatus.Text = ShortSourceAccountLabel(bili, "推荐需登录");
            int active = 0, pending = 0;
            updatingSourceChoices = true;
            try
            {
                foreach (var choice in sourceChoices)
                {
                    bool featured = choice.Key == ShortSource.DouyinFeatured;
                    bool supported = choice.Key != ShortSource.DouyinNearby;
                    var account = choice.Key == ShortSource.BilibiliRecommended ? bili : douyin;
                    bool enabled = supported && (featured || account != null && account.SignedIn);
                    bool selected = supported && shortSources.Contains(choice.Key);
                    choice.Value.IsEnabled = enabled;
                    choice.Value.IsChecked = enabled && selected;
                    AutomationProperties.SetHelpText(choice.Value, enabled ? "" : supported ?
                        ShortSourceAccountLabel(account, "请前往右上角账号管理登录") : "暂不支持");
                    if (enabled && selected)
                        active++;
                    else if (selected && !IsShortSourceSignedOut(account))
                        pending++;
                }
            }
            finally { updatingSourceChoices = false; }
            string summary = active == 0 ? "勾选至少一个可用频道" : "已选 " + active + " 个频道";
            if (pending > 0)
                summary += " · " + pending + " 个待确认";
            RefreshShortSourceAction(summary);
        }

        private void SetShortSourceNotice(string message, bool retry = false)
        {
            shortSourceNotice = message;
            retryShortSource = retry;
            RefreshShortSourceNotice();
        }

        private void RefreshShortSourceNotice()
        {
            bool inPanel = sourceSettings != null && sourceSettings.IsVisible;
            var active = ActiveShort;
            var notice = shortSourceNotice;
            bool taking = shortFlight != null && IsCurrentFlight(shortFlight) || ShortAcceptancePending;
            bool canLead = CanLeadShort;
            bool first = active != null && active.Work == null;
            bool hasSources = canLead && AvailableShortSources().Length != 0;
            bool initialAction = first && canLead && !taking && !retryShortSource;
            string prompt = first && !canLead ? "正在等待房间开始播放。" :
                first && taking && !inPanel ? "正在取片…" : "";
            player.SetShortRoomPrompt(prompt, initialAction && !inPanel ? (hasSources ? "开始刷" : "选择来源") : null,
                hasSources);
            if (notice == null && taking && !first)
                notice = "正在取片…";
            bool showNotice = active != null && !inPanel && !string.IsNullOrEmpty(notice);
            Get<Border>("ShortSourceNotice").Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
            Get<Border>("ShortPreviousBoundary").Visibility = !showNotice && !inPanel && CanLeadShort && AtEarliestShort
                ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("ShortSourceNoticeText").Text = notice ?? "";
            var retry = Get<Button>("RetryShortSource");
            retry.Visibility = canLead && retryShortSource ? Visibility.Visible : Visibility.Collapsed;
            retry.IsEnabled = hasSources && !taking && shortNavigation == System.Guid.Empty && !player.IsReadingWorkComments;
            if (sourceSettings != null)
                RefreshShortSourceSettings();
        }

        private void RefreshShortSourceAction(string summary)
        {
            var active = ActiveShort;
            bool taking = shortFlight != null && IsCurrentFlight(shortFlight) || ShortAcceptancePending;
            bool canStart = CanLeadShort && !taking && shortNavigation == System.Guid.Empty &&
                !player.IsReadingWorkComments && shortSources.Rotation().Any(IsShortSourceEnabled);
            startFromSources.Visibility = canStart && (active.Work == null || retryShortSource)
                ? Visibility.Visible : Visibility.Collapsed;
            startFromSources.Content = retryShortSource ? "重试取片" : "开始刷";
            sourceSummary.Text = shortSourceNotice ?? (taking ? "正在取片…" : summary);
        }

        private string ShortReadNotice(ShortSource[] sources)
        {
            if (sources.Length == 0)
                return ShortSourcePrompt();
            if (shortRotation.Pending(sources).Any())
                return "来源仍在加载，可稍后再试或调整来源。";
            var misses = shortRotation.Failures(sources).ToArray();
            if (misses.Length == 1 && misses[0] == ShortFeedMiss.Empty)
                return "暂时没有推荐作品，可调整来源。";
            if (misses.Contains(ShortFeedMiss.RateLimited))
                return "来源请求过于频繁，可稍后重试或调整来源。";
            if (misses.Length == 1 && misses[0] == ShortFeedMiss.LoginRequired)
                return "所选频道需要登录，可在「账号管理」处理或调整来源。";
            return "暂时无法打开所选来源，可重试或调整来源。";
        }

        private static bool IsShortSourceSignedOut(PlatformAccountStatus account)
        {
            return account != null && account.Outcome == "signed-out";
        }

        private static string ShortSourceAccountLabel(PlatformAccountStatus account, string signedOutLabel)
        {
            if (account == null)
                return "正在确认…";
            return account.SignedIn ? "已登录" : IsShortSourceSignedOut(account) ? signedOutLabel : "暂时无法确认";
        }
    }
}
