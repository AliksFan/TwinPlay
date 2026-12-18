using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private Button biliQualityButton;
        private TextBlock biliQualityValue;
        private ContextMenu biliQualityMenu;
        private BilibiliQualitySample webQuality;
        private int? pendingWebQuality;
        private int? unconfirmedWebQuality;
        private long webQualityRequest;
        private double webQualityDeadline;
        private double webQualityReloadAfter;
        private bool webQualityReloaded;
        private string webQualityFeedback;

        private void InitializeBiliQuality()
        {
            var button = Find<Button>("BiliQuality");
            var value = Find<TextBlock>("BiliQualityValue");
            if (button == null || value == null)
                return;
            biliQualityButton = button;
            biliQualityValue = value;
            button.Click += OpenBiliQuality;
            button.IsVisibleChanged += delegate { if (!button.IsVisible) CloseBiliQualityMenu(); };
            UpdateBiliQualityControl();
        }

        private void OpenBiliQuality(object sender, RoutedEventArgs args)
        {
            if (web == null || web.Settings || web.Error != null || holdingForSolo)
                return;
            ShowPlaybackControls();
            var menu = NewMenu(biliQualityButton);
            AutomationProperties.SetName(menu, "B 站画质");
            biliQualityMenu = menu;
            PopulateBiliQualityMenu();
            menu.Closed += delegate
            {
                if (biliQualityButton.ContextMenu == menu)
                    biliQualityButton.ContextMenu = null;
                if (biliQualityMenu == menu)
                    biliQualityMenu = null;
            };
            biliQualityButton.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private void PopulateBiliQualityMenu()
        {
            var menu = biliQualityMenu;
            menu.Items.Clear();
            var options = webQuality == null ? null : webQuality.Options;
            if (webQualityFeedback != null || pendingWebQuality.HasValue || options == null)
                AddMenuItem(menu, BiliQualityStatus, null);
            if (options == null)
                return;
            var browser = web;
            if (options.Any(option => option.Login))
                HintAccountLogin("B 站");
            foreach (var option in options.OrderBy(option => option.Id == 0))
            {
                var badge = option.Badge ?? "";
                bool membership = badge.Contains("会员") || badge.IndexOf("VIP", StringComparison.OrdinalIgnoreCase) >= 0;
                var suffix = option.Login ? "未登录" : membership ? "需会员" : option.Disabled ? "当前视频不支持" : badge;
                var label = suffix.Length == 0 ? option.Label : option.Label + " · " + suffix;
                Action select = option.Login || option.Disabled || pendingWebQuality.HasValue
                    ? null : (Action)(() => SelectBiliQuality(browser, option.Id));
                var item = AddMenuItem(menu, label, select);
                item.Tag = option.Id;
                item.MinHeight = 28;
                AutomationProperties.SetAutomationId(item, "BiliQuality" + option.Id.ToString(CultureInfo.InvariantCulture));
            }
            HighlightBiliQuality();
        }

        private void HighlightBiliQuality()
        {
            var selected = CheckedQuality(webQuality);
            foreach (MenuItem item in biliQualityMenu.Items)
            {
                item.IsChecked = item.Tag is int && selected == (int)item.Tag;
                item.FontWeight = item.IsChecked ? FontWeights.SemiBold : FontWeights.Normal;
                if (item.IsChecked)
                    item.Foreground = (Brush)mainWindow.FindResource("CinemaAccent");
                else
                    item.ClearValue(Control.ForegroundProperty);
            }
        }

        private static int? CheckedQuality(BilibiliQualitySample sample)
        {
            return sample == null ? null : sample.Selected == 0 ? 0 : sample.Actual;
        }

        private void SelectBiliQuality(BilibiliBrowser browser, int id)
        {
            if (web != browser || browser.Settings || browser.Error != null || holdingForSolo || pendingWebQuality.HasValue)
                return;
            var now = PlaybackState.Now;
            webQualityRequest++;
            pendingWebQuality = id;
            webQualityDeadline = now + 12;
            webQualityReloadAfter = now + 2;
            webQualityReloaded = false;
            unconfirmedWebQuality = null;
            webQualityFeedback = null;
            webSampleAfter = 0;
            UpdateBiliQualityControl();
        }

        private void ReadWebQuality(BilibiliSample sample, long requestId)
        {
            if (biliQualityButton == null)
                return;
            var previous = webQuality;
            webQuality = sample.Quality;
            var before = previous == null ? null : previous.Options;
            var after = webQuality == null ? null : webQuality.Options;
            bool menuChanged = !SameQualityOptions(before, after);
            if (unconfirmedWebQuality.HasValue && ConfirmsQuality(webQuality, unconfirmedWebQuality.Value))
            {
                unconfirmedWebQuality = null;
                webQualityFeedback = null;
                menuChanged = true;
            }
            if (pendingWebQuality.HasValue && requestId == webQualityRequest && sample.QualityDispatch != null)
            {
                var requested = pendingWebQuality.Value;
                bool confirmed = ConfirmsQuality(webQuality, requested);
                if (sample.QualityDispatch == "unavailable")
                    webQualityFeedback = "当前视频不支持此清晰度。";
                else if (confirmed)
                {
                    RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                        "BILI_QUALITY_APPLIED cid={0} selected={1} actual={2} frame={3}x{4} position={5:F3} playing={6}",
                        sample.Cid, requested, webQuality.Actual, sample.Width, sample.Height, sample.Position, !sample.Paused));
                }
                if (webQualityFeedback != null || confirmed)
                {
                    pendingWebQuality = null;
                    menuChanged = true;
                }
            }
            UpdateBiliQualityControl();
            if (biliQualityMenu == null)
                return;
            if (menuChanged)
                PopulateBiliQualityMenu();
            else if (CheckedQuality(previous) != CheckedQuality(webQuality))
                HighlightBiliQuality();
        }

        private static bool ConfirmsQuality(BilibiliQualitySample sample, int requested)
        {
            return sample != null && sample.Selected == requested && sample.Actual.HasValue &&
                (requested == 0 || sample.Actual == requested);
        }

        private bool RefreshPausedQualityFrame(BilibiliSample sample, long requestId, bool playing, double now)
        {
            if (playing || webQualityReloaded || now < webQualityReloadAfter ||
                !pendingWebQuality.HasValue || pendingWebQuality.Value == 0 || requestId != webQualityRequest ||
                sample.QualityDispatch != "requested" || !sample.Ready ||
                webQuality == null || webQuality.Selected != pendingWebQuality || webQuality.Actual == pendingWebQuality)
                return false;
            // Bilibili can acknowledge the preference while the paused decoder holds an
            // old buffer. Reopen the same official part once and reapply the room clock.
            webQualityReloaded = true;
            webQualityDeadline = now + 12;
            webSampleAfter = 0;
            RoomLog.Write("BILI_QUALITY_REFRESH_PAUSED cid=" + sample.Cid + " selected=" + pendingWebQuality);
            return true;
        }

        private static bool SameQualityOptions(BilibiliQualityOption[] left, BilibiliQualityOption[] right)
        {
            return left == right || left != null && right != null && left.Length == right.Length &&
                left.Zip(right, (a, b) => a.Id == b.Id && a.Label == b.Label && a.Badge == b.Badge &&
                    a.Login == b.Login && a.Disabled == b.Disabled).All(equal => equal);
        }

        private void ExpireWebQuality(double now)
        {
            if (!pendingWebQuality.HasValue || now < webQualityDeadline)
                return;
            unconfirmedWebQuality = pendingWebQuality;
            pendingWebQuality = null;
            webQualityFeedback = "B 站播放器未确认此画质。";
            UpdateBiliQualityControl();
            if (biliQualityMenu != null)
                PopulateBiliQualityMenu();
        }

        private string BiliQualityStatus
        {
            get
            {
                if (webQualityFeedback != null)
                    return webQualityFeedback;
                if (pendingWebQuality.HasValue)
                    return "正在切换画质…";
                if (webQuality != null)
                    return "正在确认实际播放画质…";
                return duration > 0 ? "暂未读取到官方画质选项。" : "正在读取 B 站画质…";
            }
        }

        private void UpdateBiliQualityControl()
        {
            if (biliQualityButton == null)
                return;
            biliQualityButton.IsEnabled = web != null && !web.Settings && web.Error == null && !holdingForSolo;
            var actual = webQuality == null || webQuality.Options == null ? null :
                Array.Find(webQuality.Options, option => option.Id == webQuality.Actual);
            string value = actual == null ? "—" :
                webQuality.Selected == 0 ? "自动 · " + actual.Label : actual.Label;
            if (biliQualityValue.Text != value)
                biliQualityValue.Text = value;
            if (AutomationProperties.GetName(biliQualityButton) != "B 站画质 " + value)
                AutomationProperties.SetName(biliQualityButton, "B 站画质 " + value);
            var tip = duration == 0 || actual == null || pendingWebQuality.HasValue || webQualityFeedback != null
                ? BiliQualityStatus : webQuality.Selected == 0 ? "自动，当前播放 " + actual.Label : "当前播放 " + actual.Label;
            if (!Equals(biliQualityButton.ToolTip, tip))
                biliQualityButton.ToolTip = tip;
        }

        private void CloseBiliQualityMenu()
        {
            if (biliQualityMenu != null)
                biliQualityMenu.IsOpen = false;
        }

        private void ResetWebQuality(string feedback = null)
        {
            webQuality = null;
            pendingWebQuality = null;
            unconfirmedWebQuality = null;
            webQualityFeedback = feedback;
            CloseBiliQualityMenu();
            UpdateBiliQualityControl();
        }
    }
}
