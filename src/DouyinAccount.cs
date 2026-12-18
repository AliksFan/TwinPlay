using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed class DouyinAccount
    {
        internal const string AccountPage = "https://www.douyin.com/?recommend=1&from_nav=1";
        private readonly Panel mount;
        private readonly DispatcherTimer timer;
        private bool stopped, refreshing, refreshAgain;
        private DateTimeOffset nextRefresh;
        private int sessionRevision;
        public PlatformAccountStatus Status { get; private set; }
        public event Action Changed;

        public DouyinAccount(Window owner, Panel mount)
        {
            this.mount = mount;
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
            timer.Tick += delegate { if (Status == null || Status.Outcome != "signed-out") Refresh(false); };
            owner.Loaded += delegate { timer.Start(); Refresh(false); };
            owner.Activated += delegate { if (owner.IsLoaded) Refresh(false); };
            owner.Closed += delegate { stopped = true; timer.Stop(); };
        }

        public async void Refresh(bool force)
        {
            if (stopped || (!force && DateTimeOffset.UtcNow < nextRefresh))
                return;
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
                int revision = sessionRevision;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                RoomLog.Write("DOUYIN_ACCOUNT_PROBE_START");
                var observed = await ProbeAsync(mount, null, () => stopped || revision != sessionRevision);
                RoomLog.Write("DOUYIN_ACCOUNT_PROBE_DONE outcome=" + observed.Outcome + " elapsedMs=" + elapsed.ElapsedMilliseconds);
                if (stopped || refreshAgain || revision != sessionRevision ||
                    observed.Outcome == "unavailable" && Status != null && Status.SignedIn)
                    continue;
                if (Status != null && Status.Outcome == observed.Outcome && Status.Nickname == observed.Nickname &&
                    Status.Uid == observed.Uid && Status.Handle == observed.Handle && Status.Number == observed.Number &&
                    Status.IdentityUrl == observed.IdentityUrl)
                    continue;
                Status = observed;
                RoomLog.Write("DOUYIN_ACCOUNT_STATE " + observed.Outcome);
                if (Changed != null)
                    Changed();
            } while (!stopped && refreshAgain);
            refreshing = false;
        }

        public void SetSession(PlatformAccountStatus status)
        {
            sessionRevision++;
            Status = status;
            nextRefresh = DateTimeOffset.UtcNow.AddSeconds(5);
            if (Changed != null)
                Changed();
        }

        internal static async Task<PlatformAccountStatus> ProbeAsync(Panel mount, string profile, Func<bool> stopped)
        {
            using (var browser = new DouyinWebView("抖音账号状态", uri => IsAccountHost(uri), suppressPlayback: true, accountProfile: profile))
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
                        while (!stopped() && browser.Error == null && DateTime.UtcNow < deadline)
                        {
                            var sample = await browser.ReadAsync<PlatformAccountStatus>(new { action = "account" });
                            if (sample != null && sample.Outcome == "signed-out")
                                return sample;
                            if (sample != null && sample.SignedIn)
                                return await ReadIdentityAsync(browser, sample, stopped);
                            await Task.Delay(400);
                        }
                    }
                }
                finally { mount.Children.Remove(view); }
            }
            return new PlatformAccountStatus { Outcome = "unavailable" };
        }

        private static async Task<PlatformAccountStatus> ReadIdentityAsync(DouyinWebView browser, PlatformAccountStatus sample, Func<bool> stopped)
        {
            Uri identity;
            if (!Uri.TryCreate(sample.IdentityUrl, UriKind.Absolute, out identity) ||
                !DouyinWork.IsOfficial(identity, "www.douyin.com") ||
                !identity.AbsolutePath.StartsWith("/user/", StringComparison.Ordinal) ||
                !await browser.NavigateAsync(identity.AbsoluteUri))
                return sample;
            var until = DateTime.UtcNow.AddSeconds(6);
            while (!stopped() && browser.Error == null && DateTime.UtcNow < until)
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

        internal static bool IsAccountHost(Uri uri)
        {
            return DouyinWork.IsOfficial(uri, "www.douyin.com") || DouyinWork.IsOfficial(uri, "sso.douyin.com") ||
                DouyinWork.IsOfficial(uri, "passport.douyin.com");
        }
    }
}
