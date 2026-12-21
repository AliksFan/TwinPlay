using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Wpf;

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
            public Button Official, SignOut;
            public bool PreviouslySignedIn;
        }

        private void AttachPlatformAccounts()
        {
            bilibiliAccount = new BilibiliAccount(window, player.CaptureBilibiliAccountRefresh);
            douyinAccount = new DouyinAccount(window, shortFeedMount);
            accountsPanel = player.CreateViewingFlyout("账号管理", "CloseAccounts", showTitle: true);
            bilibiliRow = AddAccountRow("B 站", "Bilibili", true);
            douyinRow = AddAccountRow("抖音", "Douyin", false);
            bilibiliAccount.Changed += UpdatePlatformAccounts;
            douyinAccount.Changed += UpdatePlatformAccounts;
            Get<Button>("ShowAccounts").Click += delegate
            {
                if (!player.ToggleViewingFlyout(accountsPanel, Get<Button>("ShowAccounts")))
                    return;
                if (!webViewRuntime.State.CanUseWebView)
                    return;
                bilibiliAccount.Refresh(false);
                douyinAccount.Refresh(false);
            };
            UpdatePlatformAccounts();
        }

        private AccountRow AddAccountRow(string platform, string id, bool bilibili)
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
            var actions = new WrapPanel();
            var official = AddAccountButton(actions, id + "OfficialAccount", "", () => OpenPlatformLogin(bilibili));
            var signOut = AddAccountButton(actions, id + "SignOut", "退出登录", () => SignOutPlatform(bilibili));
            AutomationProperties.SetName(signOut, platform + " · 退出登录");
            accountsPanel.Children.Add(actions);
            return new AccountRow { Status = status, Identity = identity, Official = official, SignOut = signOut };
        }

        private Button AddAccountButton(Panel actions, string id, string label, Action click)
        {
            var button = new Button
            {
                Content = label, Style = (Style)window.FindResource("PlayerButton"),
                Margin = new Thickness(0, 4, 8, 6)
            };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += delegate { click(); };
            actions.Children.Add(button);
            return button;
        }

        private void UpdatePlatformAccounts()
        {
            var bili = bilibiliAccount.Status;
            var douyin = douyinAccount.Status;
            UpdatePlatformAccountRows(bili, douyin);
            RefreshSocialSessions(bili, douyin);
            UpdateShortAccounts(bili, douyin);
        }

        private void UpdatePlatformAccountRows(PlatformAccountStatus bili, PlatformAccountStatus douyin)
        {
            UpdateAccountRow(bilibiliRow, bili, "B 站");
            UpdateAccountRow(douyinRow, douyin, "抖音");
            var runtime = webViewRuntime.State;
            foreach (var row in new[] { bilibiliRow, douyinRow })
            {
                row.Official.IsEnabled = runtime.InstallState != WebViewRuntimeInstallState.Installing || runtime.CanUseWebView;
                if (runtime.CanUseWebView)
                    continue;
                row.Status.Text = "需要 WebView2";
                row.Official.Content = WebViewInstallButton(runtime, "安装 WebView2");
                AutomationProperties.SetName(row.Official, (row == bilibiliRow ? "B 站" : "抖音") + " · " + row.Official.Content);
            }
            bool ready = bili != null && bili.SignedIn && douyin != null && douyin.SignedIn;
            Get<Canvas>("AccountsReadyMark").Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
            var button = Get<Button>("ShowAccounts");
            var label = ready ? "账号管理，两个平台均已登录" : "账号管理";
            AutomationProperties.SetName(button, label);
            if (Get<FrameworkElement>("AccountsLoginMark").Visibility != Visibility.Visible)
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
            row.Official.Content = signedIn ? "切换账号" : row.PreviouslySignedIn ? "重新登录" : "登录";
            row.SignOut.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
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

        private void OpenPlatformLogin(bool bilibili)
        {
            if (!RequireWebView())
            {
                StartWebViewInstall();
                return;
            }
            string previous;
            try { previous = PlatformWebProfiles.Current(bilibili); }
            catch (IOException) { ShowFeedback("无法读取 TwinPlay 网页资料。请检查资料目录后重试。", true); return; }
            catch (UnauthorizedAccessException) { ShowFeedback("无法读取 TwinPlay 网页资料。请检查资料目录后重试。", true); return; }

            SetSocialSessionPending(bilibili, true);
            try
            {
                var confirmed = PlatformLoginWindow.Show(window, bilibili, player.OnWebShortcut);
                if (confirmed != null)
                    ApplyPlatformSession(bilibili, previous, confirmed);
            }
            finally { SetSocialSessionPending(bilibili, false); }
        }

        private bool ConfirmPlatformSignOut(bool bilibili)
        {
            string platform = bilibili ? "B 站" : "抖音";
            var content = new StackPanel { Margin = new Thickness(20), Resources = window.Resources };
            content.Children.Add(new TextBlock
            {
                Text = "退出 " + platform + "？", FontSize = 17, FontWeight = FontWeights.SemiBold
            });
            content.Children.Add(new TextBlock
            {
                Text = "TwinPlay 将退出本机的" + platform + "账号，并重新准备该平台的视频。",
                Margin = new Thickness(0, 8, 0, 16), TextWrapping = TextWrapping.Wrap, Foreground = Muted
            });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            content.Children.Add(actions);
            var dialog = new Window
            {
                Owner = window, Title = "退出 " + platform, Content = content, Width = 362,
                Background = window.Background, Foreground = window.Foreground, ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.Height
            };
            ViewerFocus.EnableModalNavigation(dialog);
            dialog.SourceInitialized += delegate
            {
                UseDarkTitleBar(new System.Windows.Interop.WindowInteropHelper(dialog).Handle);
            };
            string id = bilibili ? "Bilibili" : "Douyin";
            var cancel = AddAccountButton(actions, id + "CancelSignOut", "取消", () => dialog.DialogResult = false);
            cancel.IsDefault = cancel.IsCancel = true;
            dialog.Loaded += delegate { cancel.Focus(); };
            var confirm = AddAccountButton(actions, id + "ConfirmSignOut", "退出 " + platform, () => dialog.DialogResult = true);
            confirm.Foreground = (System.Windows.Media.Brush)window.FindResource("EpisodeError");
            return dialog.ShowDialog() == true;
        }

        private void SignOutPlatform(bool bilibili)
        {
            if (!ConfirmPlatformSignOut(bilibili) || closing)
                return;
            SetSocialSessionPending(bilibili, true);
            try
            {
                string previous = PlatformWebProfiles.Current(bilibili);
                PlatformWebProfiles.Select(bilibili, PlatformWebProfiles.NewProfile(bilibili));
                ApplyPlatformSession(bilibili, previous, new PlatformAccountStatus { Outcome = "signed-out" });
            }
            catch (IOException) { ShowFeedback("退出未完成。请检查 TwinPlay 网页资料目录后重试。", true); }
            catch (UnauthorizedAccessException) { ShowFeedback("退出未完成。请检查 TwinPlay 网页资料目录后重试。", true); }
            finally { SetSocialSessionPending(bilibili, false); }
        }

        private void ApplyPlatformSession(bool bilibili, string previous, PlatformAccountStatus confirmed)
        {
            // The profile pointer has committed. Invalidate this platform before publishing the new identity.
            ApplyShortAccountSession(bilibili, confirmed);
            if (bilibili)
                bilibiliAccount.SetSession(confirmed);
            else
                douyinAccount.SetSession(confirmed);
            OnSocialSessionChanged(bilibili);
            player.RefreshPlatformSession(bilibili);
            RetirePlatformProfile(bilibili, previous);
        }

        private async void RetirePlatformProfile(bool bilibili, string previous)
        {
            if (string.IsNullOrEmpty(previous))
                return; // The legacy default profile can still serve the other platform.
            using (var view = new WebView2 { Width = 1, Height = 1, Focusable = false })
            {
                shortFeedMount.Children.Add(view);
                try
                {
                    var environment = await (bilibili ? BilibiliBrowser.GetEnvironmentAsync() : DouyinWebView.GetAccountEnvironmentAsync());
                    if (closing)
                        return;
                    await view.EnsureCoreWebView2Async(environment, PlatformWebProfiles.Options(environment, previous));
                    if (!closing)
                        PlatformWebProfiles.Delete(view.CoreWebView2.Profile);
                }
                catch (Exception error) { RoomLog.Write("PLATFORM_PROFILE_RETIRE " + error.GetType().Name); }
                finally { shortFeedMount.Children.Remove(view); }
            }
        }
    }
}
