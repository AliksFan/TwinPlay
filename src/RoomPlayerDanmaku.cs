using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private const string DefaultDanmakuStatus = "设置仅作用于本机的 B 站播放器。";
        private const string MissingDanmakuOption = "当前官方播放器未提供此项";

        private readonly Dictionary<string, Control> danmakuControls = new Dictionary<string, Control>();
        private readonly Dictionary<string, TextBlock> danmakuValues = new Dictionary<string, TextBlock>();
        private readonly Dictionary<string, object> danmakuPending = new Dictionary<string, object>();
        private Border danmakuPanel;
        private Button danmakuClose;
        private TextBlock danmakuStatus, danmakuFeedback;
        private DispatcherTimer danmakuEditTimer;
        private Task danmakuEdit;
        private bool? danmakuObserved;
        private bool danmakuUpdating;

        private void InitializeDanmakuPanel()
        {
            danmakuPanel = Find<Border>("DanmakuPanel");
            AutomationProperties.SetName(danmakuPanel, "弹幕观看设置");
            var dock = new DockPanel();
            danmakuPanel.Child = dock;

            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
            danmakuClose = DanmakuButton("‹", "CloseDanmaku", "返回观看设置", "CinemaButton");
            danmakuClose.Click += delegate { CloseDanmaku(returnToMore: true); };
            DockPanel.SetDock(danmakuClose, Dock.Left);
            header.Children.Add(danmakuClose);
            header.Children.Add(new TextBlock { Text = "弹幕", FontSize = 16, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center });
            DockPanel.SetDock(header, Dock.Top);
            dock.Children.Add(header);

            var body = new StackPanel();
            dock.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

            var toggle = DanmakuButton("显示弹幕", "DanmakuToggle", "显示弹幕");
            toggle.HorizontalAlignment = HorizontalAlignment.Left;
            toggle.Click += delegate
            {
                if (danmakuObserved.HasValue)
                {
                    toggle.IsEnabled = false;
                    QueueDanmakuEdit("enabled", !danmakuObserved.Value);
                }
            };
            body.Children.Add(toggle);
            danmakuControls.Add("enabled", toggle);

            AddDanmakuHeading(body, "按类型过滤");
            var filters = new WrapPanel();
            body.Children.Add(filters);
            AddDanmakuCheck(filters, "scroll", "滚动");
            AddDanmakuCheck(filters, "fixed", "固定");
            AddDanmakuCheck(filters, "color", "彩色");
            AddDanmakuCheck(filters, "special", "高级");

            AddDanmakuHeading(body, "显示");
            AddDanmakuSlider(body, "area", "显示区域", true);
            AddDanmakuSlider(body, "opacity", "不透明度", false);
            AddDanmakuSlider(body, "size", "字号", false);
            AddDanmakuSlider(body, "speed", "速度", true);

            var checks = new WrapPanel();
            body.Children.Add(checks);
            AddDanmakuCheck(checks, "scale", "随屏缩放");
            AddDanmakuCheck(checks, "subtitles", "防挡字幕");
            AddDanmakuCheck(checks, "shield", "智能防挡");

            AddDanmakuHeading(body, "官方设置");
            var pages = new WrapPanel();
            body.Children.Add(pages);
            AddDanmakuPage(pages, "keywords", "屏蔽词");
            AddDanmakuPage(pages, "sync", "同步屏蔽列表");
            AddDanmakuPage(pages, "advanced", "高级设置");

            danmakuStatus = new TextBlock { Foreground = (Brush)mainWindow.FindResource("Muted"),
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 3) };
            AutomationProperties.SetAutomationId(danmakuStatus, "DanmakuStatus");
            body.Children.Add(danmakuStatus);
            danmakuFeedback = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            body.Children.Add(danmakuFeedback);

            danmakuEditTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(135) };
            danmakuEditTimer.Tick += async delegate { await FlushDanmakuEdits(); };
        }

        private Button DanmakuButton(string content, string automationId, string label, string style = "PlayerButton")
        {
            var button = new Button { Content = content, Style = (Style)mainWindow.FindResource(style) };
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetAutomationId(button, automationId);
            return button;
        }

        private static void AddDanmakuHeading(Panel panel, string title)
        {
            panel.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 0, 2) });
        }

        private void AddDanmakuCheck(Panel panel, string id, string label)
        {
            var check = new CheckBox { Content = label, Foreground = mainWindow.Foreground,
                FontSize = 13, Height = 31, Margin = new Thickness(0, 0, 10, 0), VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(check, label);
            AutomationProperties.SetAutomationId(check, "Danmaku_" + id);
            RoutedEventHandler changed = delegate
            {
                if (!danmakuUpdating)
                    QueueDanmakuEdit(id, check.IsChecked == true);
            };
            check.Checked += changed;
            check.Unchecked += changed;
            danmakuControls.Add(id, check);
            panel.Children.Add(check);
        }

        private void AddDanmakuSlider(Panel panel, string id, string label, bool stepped)
        {
            var row = new DockPanel();
            var caption = new TextBlock { Text = label, FontSize = 13, Width = 65, VerticalAlignment = VerticalAlignment.Center };
            var readback = new TextBlock { Text = "—", FontSize = 13, Width = 57, TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(readback, Dock.Right);
            row.Children.Add(readback);
            row.Children.Add(caption);

            var range = new Slider { Minimum = 0, Maximum = 100, TickFrequency = stepped ? 25 : 5,
                IsSnapToTickEnabled = stepped, SmallChange = stepped ? 25 : 5, LargeChange = 25,
                IsMoveToPointEnabled = true, Style = (Style)mainWindow.FindResource("PlaybackSlider") };
            AutomationProperties.SetName(range, label);
            AutomationProperties.SetAutomationId(range, "Danmaku_" + id);
            range.ValueChanged += delegate
            {
                if (range.IsEnabled && !danmakuUpdating)
                    QueueDanmakuEdit(id, range.Value);
            };
            row.Children.Add(range);
            danmakuControls.Add(id, range);
            danmakuValues.Add(id, readback);
            panel.Children.Add(row);
        }

        private void AddDanmakuPage(Panel panel, string id, string label)
        {
            var button = DanmakuButton(label, "Danmaku_" + id, label);
            button.Click += async delegate { await OpenOfficialDanmakuPage(id); };
            danmakuControls.Add(id, button);
            panel.Children.Add(button);
        }

        private void OpenDanmaku()
        {
            if (web == null || web.Settings)
                return;
            CloseMore();
            SetDanmakuFeedback(null);
            UpdateDanmakuPanel(null, waiting: true);
            danmakuPanel.Visibility = Visibility.Visible;
            danmakuClose.Focus();
            webSampleAfter = 0;
        }

        private void CloseDanmaku(bool returnToMore = false)
        {
            if (!danmakuPanel.IsVisible)
                return;
            danmakuPanel.Visibility = Visibility.Collapsed;
            if (returnToMore)
                ToggleMore(danmakuButton);
            ShowPlaybackControls();
        }

        private void ResetDanmaku()
        {
            danmakuObserved = null;
            danmakuPending.Clear();
            danmakuEditTimer.Stop();
            CloseDanmaku();
        }

        private static string DanmakuToggleLabel(bool? enabled)
        {
            return enabled == null ? "显示弹幕" : enabled.Value ? "显示弹幕：开" : "显示弹幕：关";
        }

        private void ReadDanmaku(BilibiliSample sample)
        {
            if (sample.Cid != 0 && sample.Danmaku != danmakuObserved)
            {
                danmakuObserved = sample.Danmaku;
                if (danmakuObserved.HasValue)
                    RoomLog.Write("BILI_DANMAKU cid=" + sample.Cid + " enabled=" + danmakuObserved);
            }
            if (danmakuPanel.IsVisible && danmakuPending.Count == 0 && danmakuEdit == null)
            {
                bool unmounted = sample.DanmakuOptions == null || sample.DanmakuOptions.Count == 0;
                UpdateDanmakuPanel(sample.DanmakuOptions, waiting: unmounted && PlaybackState.Now < webOpening + 6);
            }
        }

        private void DisableDanmaku(string reason)
        {
            danmakuObserved = null;
            if (danmakuPanel.IsVisible)
                UpdateDanmakuPanel(null, unavailable: reason);
        }

        private void UpdateDanmakuPanel(Dictionary<string, BilibiliDanmakuOption> options, bool waiting = false, string unavailable = null)
        {
            danmakuUpdating = true;
            try
            {
                var unavailableLabels = new List<string>();
                var status = waiting ? "正在读取本机官方播放器的弹幕设置…" : unavailable ?? MissingDanmakuOption;
                var toggle = (Button)danmakuControls["enabled"];
                if (!Equals(toggle.Content, DanmakuToggleLabel(danmakuObserved)))
                {
                    toggle.Content = DanmakuToggleLabel(danmakuObserved);
                    AutomationProperties.SetName(toggle, (string)toggle.Content);
                }
                SetDanmakuAvailability(toggle, danmakuObserved.HasValue ? null : status);

                foreach (var pair in danmakuControls)
                {
                    if (pair.Key == "enabled")
                        continue;
                    var control = pair.Value;
                    BilibiliDanmakuOption value = null;
                    if (options != null)
                        options.TryGetValue(pair.Key, out value);
                    string reason = value == null ? status : value.Unavailable;
                    SetDanmakuAvailability(control, reason);
                    if (reason != null && !waiting)
                    {
                        unavailableLabels.Add(AutomationProperties.GetName(control));
                    }
                    var check = control as CheckBox;
                    if (check != null)
                        check.IsChecked = value == null ? false : value.Checked == true;
                    var range = control as Slider;
                    if (range != null && !range.IsMouseCaptureWithin)
                    {
                        var position = value == null ? null : value.Position;
                        range.Value = position ?? 0;
                        danmakuValues[pair.Key].Text = position.HasValue ? value.Label : "—";
                    }
                }
                string description = waiting ? status : unavailable ?? DefaultDanmakuStatus;
                if (unavailable == null && unavailableLabels.Count != 0)
                    description += " 当前不可用：" + string.Join("、", unavailableLabels) + "。";
                BilibiliDanmakuOption sync;
                if (options != null && options.TryGetValue("sync", out sync) && sync.Unavailable != null)
                    description += " " + sync.Unavailable + "。";
                if (danmakuStatus.Text != description)
                    danmakuStatus.Text = description;
            }
            finally { danmakuUpdating = false; }
        }

        private static void SetDanmakuAvailability(Control control, string reason)
        {
            control.IsEnabled = reason == null;
            if (!Equals(control.ToolTip, reason))
            {
                control.ToolTip = reason;
                ToolTipService.SetShowOnDisabled(control, true);
                AutomationProperties.SetHelpText(control, reason ?? "");
            }
        }

        private void SetDanmakuFeedback(string failure)
        {
            danmakuFeedback.Text = failure ?? "";
            danmakuFeedback.Visibility = failure == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void QueueDanmakuEdit(string id, object value)
        {
            danmakuPending[id] = value;
            SetDanmakuFeedback(null);
            danmakuEditTimer.Stop();
            danmakuEditTimer.Start();
        }

        private async Task FlushDanmakuEdits()
        {
            danmakuEditTimer.Stop();
            var browser = web;
            if (danmakuEdit != null)
                await danmakuEdit;
            while (web == browser && browser != null && !browser.Settings && danmakuPending.Count != 0)
            {
                var change = danmakuPending.First();
                danmakuPending.Remove(change.Key);
                var pending = browser.EditDanmakuAsync(change.Key, change.Value);
                danmakuEdit = pending;
                bool applied = await pending;
                if (danmakuEdit == pending)
                    danmakuEdit = null;
                if (web != browser)
                    return;
                if (!applied)
                    SetDanmakuFeedback("官方播放器未确认刚才的修改，请重试。");
                webSampleAfter = 0;
            }
        }

        private async Task OpenOfficialDanmakuPage(string id)
        {
            var browser = web;
            await FlushDanmakuEdits();
            if (browser == null || browser != web || browser.Settings || browser.RuntimeVersion == null ||
                browser.Error != null || !danmakuPanel.IsVisible)
                return;
            ToggleWebSettings();
            if (!await browser.EditDanmakuAsync(id, null) && web == browser && browser.Settings)
            {
                ToggleWebSettings();
                OpenDanmaku();
                SetDanmakuFeedback("当前官方页面没有打开此项，请重试。");
            }
        }
    }
}
