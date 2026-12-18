using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal sealed class BilibiliAccount
    {
        private readonly Panel mount;
        private BilibiliAccountProbe probe;
        private readonly Func<Action> capturePlayerRefresh;
        private readonly DispatcherTimer timer;
        public event Action Changed;
        public PlatformAccountStatus Status { get; private set; }
        private PlatformAccountStatus confirmedStatus;
        private DateTimeOffset nextRefresh;
        private int sessionRevision;
        private bool refreshing;
        private bool queued;
        private bool stopped;

        public BilibiliAccount(Window owner, Func<Action> capturePlayerRefresh)
        {
            this.capturePlayerRefresh = capturePlayerRefresh;
            mount = (Panel)owner.Content;
            probe = new BilibiliAccountProbe(mount);
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
            timer.Tick += delegate { Refresh(false); };
            owner.Activated += delegate { if (owner.IsLoaded) Refresh(false); };
            owner.Loaded += delegate { timer.Start(); Refresh(false); };
            owner.Closed += delegate
            {
                stopped = true;
                timer.Stop();
                probe.Dispose();
            };
        }

        public void SetSession(PlatformAccountStatus status)
        {
            sessionRevision++;
            probe.Dispose();
            probe = new BilibiliAccountProbe(mount);
            confirmedStatus = Status = status;
            nextRefresh = DateTimeOffset.UtcNow.AddSeconds(5);
            if (Changed != null)
                Changed();
        }

        public async void Refresh(bool force)
        {
            if (stopped || (!force && DateTimeOffset.UtcNow < nextRefresh))
                return;
            if (refreshing)
            {
                queued |= force;
                return;
            }

            refreshing = true;
            do
            {
                force |= queued;
                queued = false;
                nextRefresh = DateTimeOffset.UtcNow.AddSeconds(4);
                var refreshPlayer = capturePlayerRefresh();
                int revision = sessionRevision;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                RoomLog.Write("BILI_ACCOUNT_PROBE_START");
                var observed = await probe.ReadAsync();
                RoomLog.Write("BILI_ACCOUNT_PROBE_DONE outcome=" + observed.Outcome + " elapsedMs=" + elapsed.ElapsedMilliseconds);
                if (stopped || queued || revision != sessionRevision)
                    continue;
                if (force)
                    RoomLog.Write("BILI_ACCOUNT_REFRESH " + observed.Outcome);
                if (observed.Outcome == "unavailable" && Status != null && Status.SignedIn)
                    continue;
                if (observed.Outcome != "unavailable")
                {
                    bool sessionChanged = confirmedStatus == null ? observed.Outcome == "signed-in" :
                        confirmedStatus.Outcome != observed.Outcome || confirmedStatus.Uid != observed.Uid;
                    confirmedStatus = observed;
                    if (sessionChanged && refreshPlayer != null)
                        refreshPlayer();
                }
                if (Status != null && Status.Outcome == observed.Outcome && Status.Nickname == observed.Nickname &&
                    Status.Uid == observed.Uid)
                    continue;
                if (Status == null || Status.Outcome != observed.Outcome)
                    RoomLog.Write("BILI_ACCOUNT_STATE " + observed.Outcome);
                Status = observed;
                if (Changed != null)
                    Changed();
            } while (!stopped && queued);
            refreshing = false;
        }
    }

    internal sealed class PlatformAccountStatus
    {
        public string Outcome { get; set; }
        public string Nickname { get; set; }
        public string Uid { get; set; }
        public string Handle { get; set; }
        public string Number { get; set; }
        public string IdentityUrl { get; set; }
        public bool SignedIn { get { return Outcome == "signed-in"; } }
        public bool HasConfirmedIdentity
        {
            get { return SignedIn && (!string.IsNullOrEmpty(Uid) ||
                !string.IsNullOrEmpty(Number) || !string.IsNullOrEmpty(Handle)); }
        }
    }

    internal sealed class BilibiliAccountProbe : IDisposable
    {
        private const string AccountUrl = "https://api.bilibili.com/x/web-interface/nav";
        private const string ReadIdentity = @"(function () {
            if (location.href !== 'https://api.bilibili.com/x/web-interface/nav' || !document.body) return null;
            try {
                const value = JSON.parse(document.body.innerText);
                const data = value && value.data;
                if (value && (value.code === -101 || (value.code === 0 && data && data.isLogin === false)))
                    return { Outcome: 'signed-out' };
                if (!value || value.code !== 0 || !data || data.isLogin !== true ||
                    typeof data.uname !== 'string' || !data.uname.trim()) return null;
                const uid = Number.isSafeInteger(data.mid) || typeof data.mid === 'string' ? String(data.mid) : '';
                if (!/^[1-9][0-9]{0,19}$/.test(uid)) return null;
                return { Outcome: 'signed-in', Nickname: data.uname.slice(0, 100), Uid: uid };
            } catch (_) { return null; }
        })()";
        private readonly Panel mount;
        private readonly Canvas surface = new Canvas { Visibility = Visibility.Hidden, IsHitTestVisible = false };
        private WebView2 view;
        private readonly string profile;
        private bool disposed;

        public BilibiliAccountProbe(Panel mount, string profile = null)
        {
            this.mount = mount;
            this.profile = profile;
            Panel.SetZIndex(surface, -1);
        }

        public async Task<PlatformAccountStatus> ReadAsync()
        {
            if (disposed)
                return new PlatformAccountStatus { Outcome = "unavailable" };
            try
            {
                if (view == null)
                {
                    // Current runtimes can reject a native playback controller when a
                    // composition controller is the first view on the shared profile.
                    view = new WebView2 { Width = 4, Height = 4, Focusable = false };
                    surface.Children.Add(view);
                    mount.Children.Add(surface);
                }
                var read = ReadFromViewAsync(view);
                if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(12))) == read)
                    return await read ?? new PlatformAccountStatus { Outcome = "unavailable" };
            }
            catch (Exception)
            {
                // Startup and navigation can fail independently of the site's authentication state.
            }

            CloseView();
            return new PlatformAccountStatus { Outcome = "unavailable" };
        }

        private async Task<PlatformAccountStatus> ReadFromViewAsync(WebView2 requested)
        {
            if (requested.CoreWebView2 == null)
            {
                var currentProfile = profile ?? PlatformWebProfiles.Current(true);
                var environment = await BilibiliBrowser.GetEnvironmentAsync();
                if (requested != view || disposed)
                    return null;
                try { await requested.EnsureCoreWebView2Async(environment,
                    PlatformWebProfiles.Options(environment, currentProfile)); }
                catch
                {
                    if (requested == view && !disposed)
                        BilibiliBrowser.DiscardEnvironment(environment);
                    throw;
                }
                if (requested != view || disposed)
                    return null;
                var settings = requested.CoreWebView2.Settings;
                settings.AreDevToolsEnabled = false;
                settings.IsScriptEnabled = false;
                settings.IsWebMessageEnabled = false;
                requested.CoreWebView2.NavigationStarting += delegate(object sender, CoreWebView2NavigationStartingEventArgs args)
                {
                    args.Cancel = args.Uri != AccountUrl;
                };
                requested.CoreWebView2.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs args)
                {
                    args.Handled = true;
                };
                requested.CoreWebView2.DownloadStarting += delegate(object sender, CoreWebView2DownloadStartingEventArgs args)
                {
                    args.Cancel = true;
                };
            }

            var browser = requested.CoreWebView2;
            var navigated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<CoreWebView2NavigationCompletedEventArgs> onComplete = delegate(object sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                navigated.TrySetResult(args.IsSuccess && args.HttpStatusCode == 200 && browser.Source == AccountUrl);
            };
            browser.NavigationCompleted += onComplete;
            try
            {
                browser.Navigate(AccountUrl);
                if (!await navigated.Task || requested != view || disposed)
                    return null;
                var projected = await browser.ExecuteScriptAsync(ReadIdentity);
                var status = new JavaScriptSerializer().Deserialize<PlatformAccountStatus>(projected);
                if (status != null && status.Outcome == "signed-out")
                    return status;
                ulong uid;
                return status != null && status.Outcome == "signed-in" && !string.IsNullOrWhiteSpace(status.Nickname) &&
                    ulong.TryParse(status.Uid, NumberStyles.None, CultureInfo.InvariantCulture, out uid) && uid > 0 ? status : null;
            }
            finally { if (requested == view) browser.NavigationCompleted -= onComplete; }
        }

        private void CloseView()
        {
            var closing = view;
            view = null;
            if (closing != null)
            {
                mount.Children.Remove(surface);
                surface.Children.Remove(closing);
                closing.Dispose();
            }
        }

        public void Dispose()
        {
            disposed = true;
            CloseView();
        }
    }
}
