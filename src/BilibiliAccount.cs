using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal sealed class BilibiliAccount
    {
        private const string SignedOutLabel = "登录 B 站";
        private static BilibiliAccount current;
        private readonly Window owner;
        private readonly BilibiliAccountProbe probe;
        private readonly Func<Action> capturePlayerRefresh;
        private readonly DispatcherTimer timer;
        private event Action Changed;
        private Window activeEntryWindow;
        private BilibiliAccountStatus status;
        private BilibiliAccountStatus confirmedStatus;
        private DateTimeOffset nextRefresh;
        private DateTimeOffset identityExpires;
        private bool refreshing;
        private bool queued;
        private bool stopped;

        private BilibiliAccount(Window owner, Func<Action> capturePlayerRefresh)
        {
            this.owner = owner;
            this.capturePlayerRefresh = capturePlayerRefresh;
            probe = new BilibiliAccountProbe((Panel)owner.Content);
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
            timer.Tick += delegate { if (activeEntryWindow != null && activeEntryWindow.IsActive) Refresh(false); };
            owner.Loaded += delegate { timer.Start(); Refresh(false); };
            owner.Closed += delegate
            {
                stopped = true;
                timer.Stop();
                BilibiliLoginWindow.AccountPageClosed -= OnAccountPageClosed;
                probe.Dispose();
                if (current == this)
                    current = null;
            };
            BilibiliLoginWindow.AccountPageClosed += OnAccountPageClosed;
        }

        public static void Initialize(Window owner, Button button, TextBlock value, Action<bool> openOfficial,
            Func<Action> capturePlayerRefresh, Action<BilibiliAccountStatus, Action, bool> showIdentity)
        {
            current = new BilibiliAccount(owner, capturePlayerRefresh);
            Attach(owner, button, openOfficial, value, showIdentity);
        }

        public static void Attach(Window window, Button button, Action<bool> openOfficial,
            TextBlock value = null, Action<BilibiliAccountStatus, Action, bool> showIdentity = null)
        {
            var account = current;
            Action manage = () => openOfficial(true);
            Action update = delegate
            {
                account.UpdateButton(button, value);
                if (showIdentity != null)
                    showIdentity(account.SignedInIdentity, manage, false);
            };
            account.Changed += update;
            window.Closed += delegate
            {
                account.Changed -= update;
                if (account.activeEntryWindow == window)
                    account.activeEntryWindow = account.owner;
            };
            window.Activated += delegate
            {
                account.activeEntryWindow = window;
                account.Refresh(false);
            };
            button.IsVisibleChanged += delegate
            {
                if (button.IsVisible)
                    account.Refresh(false);
                else if (button.ContextMenu != null)
                    button.ContextMenu.IsOpen = false;
            };
            button.Click += delegate
            {
                var identity = account.SignedInIdentity;
                if (showIdentity == null || identity == null)
                    account.OpenEntry(button, openOfficial);
                else
                {
                    showIdentity(identity, manage, true);
                    account.Refresh(false);
                }
            };
            update();
        }

        private BilibiliAccountStatus SignedInIdentity
        {
            get { return status != null && status.Outcome == "signed-in" ? status : null; }
        }

        private void UpdateButton(Button button, TextBlock value)
        {
            var identity = SignedInIdentity;
            if (value != null)
                value.Text = identity == null ? SignedOutLabel : identity.Nickname;
            else
                button.Content = identity == null ? (object)SignedOutLabel : new TextBlock
                {
                    Text = identity.Nickname, MaxWidth = 158, TextTrimming = TextTrimming.CharacterEllipsis
                };
            AutomationProperties.SetName(button, identity == null ? SignedOutLabel : identity.Nickname);
            button.ToolTip = identity != null ? "查看 B 站账号 UID" :
                status == null ? "正在确认 B 站登录状态，也可打开官方登录页面" :
                status.Outcome == "unavailable" ? "暂时无法确认 B 站登录状态" : null;
            if (button.ContextMenu != null && button.ContextMenu.IsOpen)
            {
                if (identity == null)
                    button.ContextMenu.IsOpen = false;
                else
                    UpdateUid((MenuItem)button.ContextMenu.Items[0], identity.Uid);
            }
        }

        private static void UpdateUid(MenuItem item, string uid)
        {
            var label = "UID " + uid;
            ((TextBlock)item.Header).Text = label;
            AutomationProperties.SetName(item, label);
        }

        private void OpenEntry(Button button, Action<bool> openOfficial)
        {
            if (status == null || status.Outcome != "signed-in")
            {
                openOfficial(false);
                return;
            }

            var menu = new ContextMenu
            {
                PlacementTarget = button, Placement = PlacementMode.Top,
                Background = owner.Background, Foreground = owner.Foreground
            };
            var uid = new MenuItem { Header = new TextBlock { Foreground = owner.Foreground }, IsEnabled = false };
            UpdateUid(uid, status.Uid);
            AutomationProperties.SetAutomationId(uid, "BilibiliAccountUid");
            var manage = new MenuItem { Header = "前往 B 站切换账号或退出" };
            AutomationProperties.SetAutomationId(manage, "ManageBilibiliAccount");
            manage.Click += delegate
            {
                button.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => openOfficial(true)));
            };
            menu.Items.Add(uid);
            menu.Items.Add(manage);
            menu.Closed += delegate { if (button.ContextMenu == menu) button.ContextMenu = null; };
            button.ContextMenu = menu;
            menu.IsOpen = true;
            Refresh(false);
        }

        private void OnAccountPageClosed() { Refresh(true); }

        private async void Refresh(bool force)
        {
            if (stopped || !owner.IsLoaded || (!force && DateTimeOffset.UtcNow < nextRefresh))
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
                var observed = await probe.ReadAsync();
                if (stopped || queued)
                    continue;
                if (force)
                    RoomLog.Write("BILI_ACCOUNT_REFRESH " + observed.Outcome);
                if (observed.Outcome == "signed-in")
                    identityExpires = DateTimeOffset.UtcNow.AddSeconds(90);
                if (observed.Outcome == "unavailable" && status != null && status.Outcome == "signed-in" &&
                    DateTimeOffset.UtcNow < identityExpires && !force)
                    continue;
                if (observed.Outcome != "unavailable")
                {
                    bool sessionChanged = confirmedStatus == null ? observed.Outcome == "signed-in" :
                        confirmedStatus.Outcome != observed.Outcome || confirmedStatus.Uid != observed.Uid;
                    confirmedStatus = observed;
                    if (sessionChanged && refreshPlayer != null)
                        refreshPlayer();
                }
                if (status != null && status.Outcome == observed.Outcome && status.Nickname == observed.Nickname &&
                    status.Uid == observed.Uid)
                    continue;
                if (status == null || status.Outcome != observed.Outcome)
                    RoomLog.Write("BILI_ACCOUNT_STATE " + observed.Outcome);
                status = observed;
                if (Changed != null)
                    Changed();
            } while (!stopped && queued);
            refreshing = false;
        }
    }

    internal sealed class BilibiliAccountStatus
    {
        public string Outcome { get; set; }
        public string Nickname { get; set; }
        public string Uid { get; set; }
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
        private bool disposed;

        public BilibiliAccountProbe(Panel mount)
        {
            this.mount = mount;
            Panel.SetZIndex(surface, -1);
        }

        public async Task<BilibiliAccountStatus> ReadAsync()
        {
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
                    return await read ?? new BilibiliAccountStatus { Outcome = "unavailable" };
            }
            catch (Exception)
            {
                // Startup and navigation can fail independently of the site's authentication state.
            }

            CloseView();
            return new BilibiliAccountStatus { Outcome = "unavailable" };
        }

        private async Task<BilibiliAccountStatus> ReadFromViewAsync(WebView2 requested)
        {
            if (requested.CoreWebView2 == null)
            {
                var environment = await BilibiliBrowser.GetEnvironmentAsync();
                if (requested != view || disposed)
                    return null;
                try { await requested.EnsureCoreWebView2Async(environment); }
                catch { BilibiliBrowser.DiscardEnvironment(environment); throw; }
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
                var status = new JavaScriptSerializer().Deserialize<BilibiliAccountStatus>(projected);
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
