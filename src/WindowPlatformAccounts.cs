using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private BilibiliAccount bilibiliAccount;
        private DouyinAccount douyinAccount;
        private AccountRow bilibiliRow, douyinRow;
        private StackPanel accountsPanel;

        private sealed class AccountRow
        {
            public TextBlock Status, Identity;
            public Button Official;
            public bool PreviouslySignedIn;
        }

        private void AttachPlatformAccounts()
        {
            bilibiliAccount = new BilibiliAccount(window, player.CaptureBilibiliAccountRefresh);
            douyinAccount = new DouyinAccount(window, shortFeedMount);
            accountsPanel = player.CreateViewingFlyout("账号管理", "CloseAccounts", showTitle: true);
            bilibiliRow = AddAccountRow("B 站", "Bilibili", OpenOfficialBilibili);
            douyinRow = AddAccountRow("抖音", "Douyin", OpenOfficialDouyin);
            bilibiliAccount.Changed += UpdatePlatformAccounts;
            douyinAccount.Changed += UpdatePlatformAccounts;
            Get<Button>("ShowAccounts").Click += delegate
            {
                if (!player.ToggleViewingFlyout(accountsPanel, Get<Button>("ShowAccounts")))
                    return;
                bilibiliAccount.Refresh(false);
                douyinAccount.Refresh(false);
            };
            UpdatePlatformAccounts();
        }

        private AccountRow AddAccountRow(string platform, string id, Action open)
        {
            var top = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var status = new TextBlock { Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(status, id + "AccountStatus");
            DockPanel.SetDock(status, Dock.Right);
            top.Children.Add(status);
            top.Children.Add(new TextBlock { Text = platform, FontWeight = FontWeights.SemiBold });
            accountsPanel.Children.Add(top);
            var identity = new TextBlock { Margin = new Thickness(0, 3, 0, 5), TextWrapping = TextWrapping.Wrap, Foreground = Muted };
            AutomationProperties.SetAutomationId(identity, id + "AccountIdentity");
            accountsPanel.Children.Add(identity);
            var official = new Button
            {
                Style = (Style)window.FindResource("PlayerButton"), HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 6)
            };
            AutomationProperties.SetAutomationId(official, id + "OfficialAccount");
            official.Click += delegate { open(); };
            accountsPanel.Children.Add(official);
            return new AccountRow { Status = status, Identity = identity, Official = official };
        }

        private void UpdatePlatformAccounts()
        {
            var bili = bilibiliAccount.Status;
            var douyin = douyinAccount.Status;
            UpdateAccountRow(bilibiliRow, bili, "B 站");
            UpdateAccountRow(douyinRow, douyin, "抖音");
            bool ready = bili != null && bili.SignedIn && douyin != null && douyin.SignedIn;
            Get<Canvas>("AccountsReadyMark").Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
            var button = Get<Button>("ShowAccounts");
            var label = ready ? "账号管理，两个平台均已登录" : "账号管理";
            AutomationProperties.SetName(button, label);
            button.ToolTip = label;
        }

        private static void UpdateAccountRow(AccountRow row, PlatformAccountStatus account, string platform)
        {
            bool signedIn = account != null && account.SignedIn;
            bool signedOut = account != null && account.Outcome == "signed-out";
            row.PreviouslySignedIn |= signedIn;
            row.Status.Text = signedIn ? "已登录" : signedOut ? (row.PreviouslySignedIn ? "已退出或登录过期" : "未登录") :
                account == null ? "正在确认…" : "暂时无法确认";
            row.Identity.Text = signedIn ? AccountIdentity(account) : "";
            row.Identity.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
            row.Official.Content = signedIn ? "在官方页面切换账号或退出" : signedOut && row.PreviouslySignedIn ?
                "前往官方页面重新登录" : "前往官方页面登录";
            AutomationProperties.SetName(row.Official, platform + " · " + row.Official.Content);
        }

        private static string AccountIdentity(PlatformAccountStatus account)
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(account.Nickname))
                lines.Add(account.Nickname);
            if (!string.IsNullOrWhiteSpace(account.Uid))
                lines.Add("UID " + account.Uid);
            if (!string.IsNullOrWhiteSpace(account.Number))
                lines.Add("抖音号 " + account.Number);
            if (!string.IsNullOrWhiteSpace(account.Handle) && string.IsNullOrWhiteSpace(account.Uid) &&
                string.IsNullOrWhiteSpace(account.Number))
                lines.Add("主页标识 " + account.Handle);
            return lines.Count == 0 ? "平台暂未提供账号名或 UID。" : string.Join("\n", lines);
        }

        private void OpenOfficialBilibili()
        {
            var status = bilibiliAccount.Status;
            BilibiliLoginWindow.Show(window, status != null && status.SignedIn);
        }

        private void OpenOfficialDouyin()
        {
            douyinAccount.OpenOfficial();
            RefreshDouyinShortFeeds();
            douyinAccount.Refresh(true);
        }
    }
}
