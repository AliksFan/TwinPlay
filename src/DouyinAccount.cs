using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed class DouyinAccount
    {
        private const string AccountPage = "https://www.douyin.com/?recommend=1&from_nav=1";
        private readonly Window owner;
        private readonly Panel mount;
        private readonly DispatcherTimer timer;
        private bool stopped, refreshing, refreshAgain;
        private DateTimeOffset nextRefresh;
        public PlatformAccountStatus Status { get; private set; }
        public event Action Changed;

        public DouyinAccount(Window owner, Panel mount)
        {
            this.owner = owner;
            this.mount = mount;
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
            timer.Tick += delegate { if (Status != null && Status.SignedIn) Refresh(false); };
            owner.Loaded += delegate { timer.Start(); Refresh(false); };
            owner.Activated += delegate { if (owner.IsLoaded) Refresh(false); };
            owner.Closed += delegate { stopped = true; timer.Stop(); };
        }

        public async void Refresh(bool force)
        {
            if (stopped || (!force && DateTimeOffset.UtcNow < nextRefresh))
                return;
            if (force && Status != null)
            {
                Status = null;
                if (Changed != null)
                    Changed();
            }
            if (refreshing)
            {
                refreshAgain |= force;
                return;
            }
            refreshing = true;
            do
            {
                refreshAgain = false;
                nextRefresh = DateTimeOffset.UtcNow.AddSeconds(5);
                var observed = await ProbeAsync();
                if (stopped || refreshAgain)
                    continue;
                if (Status != null && Status.Outcome == observed.Outcome && Status.Nickname == observed.Nickname &&
                    Status.Uid == observed.Uid && Status.Handle == observed.Handle && Status.Number == observed.Number)
                    continue;
                Status = observed;
                RoomLog.Write("DOUYIN_ACCOUNT_STATE " + observed.Outcome);
                if (Changed != null)
                    Changed();
            } while (!stopped && refreshAgain);
            refreshing = false;
        }

        private async Task<PlatformAccountStatus> ProbeAsync()
        {
            using (var browser = new DouyinWebView("抖音账号状态", uri => IsAccountHost(uri), suppressPlayback: true))
            {
                var view = browser.View;
                view.Width = 1280;
                view.Height = 750;
                view.Visibility = Visibility.Hidden;
                mount.Children.Add(view);
                try
                {
                    var opening = browser.NavigateAsync(AccountPage);
                    if (await Task.WhenAny(opening, Task.Delay(8000)) == opening && await opening)
                    {
                        var deadline = DateTime.UtcNow.AddSeconds(18);
                        while (!stopped && browser.Error == null && DateTime.UtcNow < deadline)
                        {
                            var sample = await browser.ReadAsync<PlatformAccountStatus>(new { action = "account" });
                            if (sample != null && sample.Outcome == "signed-out")
                                return sample;
                            if (sample != null && sample.SignedIn)
                                return await ReadIdentityAsync(browser, sample);
                            await Task.Delay(400);
                        }
                    }
                }
                finally { mount.Children.Remove(view); }
            }
            return new PlatformAccountStatus { Outcome = "unavailable" };
        }

        private async Task<PlatformAccountStatus> ReadIdentityAsync(DouyinWebView browser, PlatformAccountStatus sample)
        {
            Uri identity;
            if (!Uri.TryCreate(sample.IdentityUrl, UriKind.Absolute, out identity) ||
                !DouyinWork.IsOfficial(identity, "www.douyin.com") ||
                !identity.AbsolutePath.StartsWith("/user/", StringComparison.Ordinal) ||
                !await browser.NavigateAsync(identity.AbsoluteUri))
                return sample;
            var until = DateTime.UtcNow.AddSeconds(6);
            while (!stopped && browser.Error == null && DateTime.UtcNow < until)
            {
                var profile = await browser.ReadAsync<PlatformAccountStatus>(new { action = "accountProfile" });
                if (profile != null)
                {
                    if (profile.Outcome == "signed-out")
                        return profile;
                    sample.Nickname = profile.Nickname ?? sample.Nickname;
                    sample.Uid = profile.Uid;
                    sample.Number = profile.Number;
                    sample.Handle = profile.Handle ?? sample.Handle;
                    if (profile.Nickname != null && (profile.Uid != null || profile.Number != null))
                        break;
                }
                await Task.Delay(400);
            }
            return sample;
        }

        public void OpenOfficial()
        {
            using (var browser = new DouyinWebView("抖音官方账号页面", IsAccountHost, suppressPlayback: true,
                openOfficialLinks: true))
            {
                var body = new DockPanel { Resources = owner.Resources };
                var heading = new DockPanel { Margin = new Thickness(12, 5, 12, 5) };
                var note = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetAutomationId(note, "DouyinAccountPageStatus");
                var close = new Button { Content = "完成", Style = (Style)owner.FindResource("PlayerButton"), IsCancel = true };
                AutomationProperties.SetAutomationId(close, "CloseDouyinAccountPage");
                DockPanel.SetDock(close, Dock.Right);
                heading.Children.Add(close);
                heading.Children.Add(note);
                DockPanel.SetDock(heading, Dock.Top);
                body.Children.Add(heading);
                body.Children.Add(browser.View);
                var official = new Window
                {
                    Owner = owner, Title = "抖音官方账号", Content = body, Width = 1080, Height = 720,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
                    Background = owner.Background, Foreground = owner.Foreground, FontFamily = owner.FontFamily
                };
                official.SourceInitialized += delegate
                {
                    WindowController.UseDarkTitleBar(new WindowInteropHelper(official).Handle);
                };
                official.Loaded += async delegate
                {
                    note.Text = "正在打开抖音官方页面…";
                    bool opened = await browser.NavigateAsync(AccountPage);
                    var deadline = DateTime.UtcNow.AddSeconds(20);
                    while (opened && official.IsLoaded && browser.IsLoading && DateTime.UtcNow < deadline)
                        await Task.Delay(250);
                    if (official.IsLoaded)
                        note.Text = opened && !browser.IsLoading && browser.Error == null
                            ? "请在抖音页面右上角登录，或打开头像菜单切换账号、退出。完成后返回 TwinPlay。"
                            : browser.Error ?? "抖音官方页面加载超时，请关闭后重试。";
                };
                official.ShowDialog();
            }
        }

        private static bool IsAccountHost(Uri uri)
        {
            return DouyinWork.IsOfficial(uri, "www.douyin.com") || DouyinWork.IsOfficial(uri, "sso.douyin.com") ||
                DouyinWork.IsOfficial(uri, "passport.douyin.com");
        }
    }
}
