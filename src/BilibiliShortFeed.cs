using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal enum BilibiliFeedStatus { Ready, LoginRequired, Empty, Unavailable, UnsupportedChannel }

    internal sealed class BilibiliFeedResult
    {
        public BilibiliFeedStatus Status { get; private set; }
        public EpisodeSource Source { get; private set; }
        public string Message { get; private set; }
        public string CoverUrl { get; private set; }

        internal BilibiliFeedResult(BilibiliFeedStatus status, string message, EpisodeSource source = null, string coverUrl = null)
        {
            Status = status;
            Message = message;
            Source = source;
            CoverUrl = coverUrl;
        }
    }

    internal sealed class BilibiliShortFeed : IDisposable
    {
        public const string Recommended = "recommended";
        private const string HomeUrl = "https://www.bilibili.com/";
        private static readonly Lazy<string> PageScript = new Lazy<string>(() =>
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("TwinPlay.BilibiliShortFeed.js")))
                return reader.ReadToEnd().TrimEnd();
        });
        private readonly Panel mount;
        private readonly Canvas surface = new Canvas { Visibility = Visibility.Hidden, IsHitTestVisible = false };
        private readonly BilibiliAccountProbe account;
        private readonly bool allowSignedOut;
        private readonly SemaphoreSlim serial = new SemaphoreSlim(1);
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private CancellationTokenSource session = new CancellationTokenSource();
        private WebView2 view;
        private string accountKey;
        private bool disposed;

        public BilibiliShortFeed(Panel mount) : this(mount, false) { }

        // The probe can examine the public feed under its own clean profile.
        internal BilibiliShortFeed(Panel mount, bool allowSignedOut)
        {
            this.mount = mount;
            this.allowSignedOut = allowSignedOut;
            account = new BilibiliAccountProbe(mount);
            Panel.SetZIndex(surface, -1);
        }

        public async Task<BilibiliFeedResult> NextAsync(string channel, EpisodeSource current, CancellationToken cancellationToken,
            bool consume = true, string[] recentUrls = null, bool refresh = false)
        {
            mount.Dispatcher.VerifyAccess();
            cancellationToken.ThrowIfCancellationRequested();
            if (channel != Recommended)
                return new BilibiliFeedResult(BilibiliFeedStatus.UnsupportedChannel, "这个 B 站频道尚不可用。");
            if (disposed)
                throw new ObjectDisposedException("BilibiliShortFeed");

            using (var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Token))
            {
                await serial.WaitAsync(request.Token);
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(request.Token))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(27));
                    try { return await ReadNextAsync(current, deadline.Token, consume, recentUrls ?? new string[0], refresh); }
                    catch (OperationCanceledException)
                    {
                        ClosePage();
                        request.Token.ThrowIfCancellationRequested();
                        return Unavailable();
                    }
                    catch (Exception error)
                    {
                        if (!(error is COMException || error is InvalidOperationException || error is ArgumentException ||
                            error is WebView2RuntimeNotFoundException))
                            throw;
                        ClosePage();
                        request.Token.ThrowIfCancellationRequested();
                        return Unavailable();
                    }
                    finally { serial.Release(); }
                }
            }
        }

        public void Commit(EpisodeSource source) { seen.Add(source.Url); }

        private async Task<BilibiliFeedResult> ReadNextAsync(EpisodeSource current, CancellationToken token, bool consume,
            string[] recentUrls, bool refresh)
        {
            var identity = await account.ReadAsync();
            token.ThrowIfCancellationRequested();
            if (identity.Outcome == "unavailable")
            {
                ClosePage();
                return Unavailable();
            }
            if (identity.Outcome != "signed-in" && !(allowSignedOut && identity.Outcome == "signed-out"))
            {
                ClearFeed();
                return identity.Outcome == "signed-out"
                    ? new BilibiliFeedResult(BilibiliFeedStatus.LoginRequired, "请先在 TwinPlay 的 B 站官方页面登录。")
                    : Unavailable();
            }
            var key = identity.Uid ?? "";
            if (key != accountKey)
            {
                ClearFeed();
                accountKey = key;
            }
            if (consume && current != null && current.IsWeb && !current.IsBangumi && EpisodeSource.IsBvid(current.Bvid))
                seen.Add(current.Url);
            if (refresh)
                ClosePage();
            if (view == null && !await OpenPageAsync(token, refresh))
            {
                ClosePage();
                return Unavailable();
            }

            var core = view.CoreWebView2;
            bool foundFeed = false;
            bool repeated = false;
            for (int attempt = 0; attempt < 13; attempt++)
            {
                if (core.Source != HomeUrl)
                {
                    foundFeed = false;
                    break;
                }
                var response = await BeforeCancellation(core.ExecuteScriptAsync(PageScript.Value + "(false)"), token);
                var page = json.Deserialize<FeedPage>(response);
                if (page == null || page.Blocked)
                {
                    foundFeed = false;
                    break;
                }
                foundFeed |= page.FeedPresent;
                foreach (var card in page.Cards ?? new FeedCard[0])
                {
                    EpisodeSource source;
                    if (card == null || !EpisodeSource.TryBilibili(card.Url, out source) || source.IsBangumi)
                        continue;
                    token.ThrowIfCancellationRequested();
                    if (recentUrls.Contains(source.Url))
                    {
                        if (!repeated)
                            RoomLog.Write("SHORT_FEED_SKIP_RECENT channel=BilibiliRecommended count=" + recentUrls.Length);
                        repeated = true;
                        continue;
                    }
                    if ((current == null || source.Url != current.Url) && !seen.Contains(source.Url))
                    {
                        if (consume)
                            Commit(source);
                        return new BilibiliFeedResult(BilibiliFeedStatus.Ready, null,
                            new EpisodeSource(source.Bvid, source.Part, 0, card.Title), card.CoverUrl);
                    }
                }
                if (attempt == 1 || attempt == 5 || attempt == 9)
                    await BeforeCancellation(core.ExecuteScriptAsync(PageScript.Value + "(true)"), token);
                await Task.Delay(600, token);
            }
            if (foundFeed)
                return new BilibiliFeedResult(BilibiliFeedStatus.Empty, repeated ? "B 站暂未提供不同于最近已播作品的推荐。" :
                    "B 站推荐暂时没有新的可定位投稿。");
            ClosePage();
            return Unavailable();
        }

        private async Task<bool> OpenPageAsync(CancellationToken token, bool refresh)
        {
            var opened = new WebView2 { Width = 1250, Height = 800, Focusable = false, IsHitTestVisible = false };
            view = opened;
            surface.Children.Add(opened);
            mount.Children.Add(surface);
            var profile = PlatformWebProfiles.Current(true);
            var environment = await BeforeCancellation(BilibiliBrowser.GetEnvironmentAsync(), token);
            try { await BeforeCancellation(opened.EnsureCoreWebView2Async(environment,
                PlatformWebProfiles.Options(environment, profile)), token); }
            catch
            {
                if (!token.IsCancellationRequested)
                    BilibiliBrowser.DiscardEnvironment(environment);
                throw;
            }
            var core = opened.CoreWebView2;
            core.IsMuted = true;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            ulong navigation = 0;
            core.NavigationStarting += (sender, args) =>
            {
                args.Cancel = args.Uri != HomeUrl;
                if (!args.Cancel) navigation = args.NavigationId;
            };
            core.NewWindowRequested += (sender, args) => args.Handled = true;
            core.DownloadStarting += (sender, args) => args.Cancel = true;
            core.PermissionRequested += (sender, args) => args.State = CoreWebView2PermissionState.Deny;
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<CoreWebView2DOMContentLoadedEventArgs> domReady = (sender, args) =>
            {
                if (args.NavigationId == navigation) loaded.TrySetResult(core.Source == HomeUrl);
            };
            EventHandler<CoreWebView2NavigationCompletedEventArgs> complete = (sender, args) =>
            {
                if (args.NavigationId == navigation)
                    loaded.TrySetResult(args.IsSuccess && args.HttpStatusCode < 400 && core.Source == HomeUrl);
            };
            core.DOMContentLoaded += domReady;
            core.NavigationCompleted += complete;
            try
            {
                if (refresh)
                    core.NavigateWithWebResourceRequest(environment.CreateWebResourceRequest(HomeUrl, "GET", null, "Cache-Control: no-cache"));
                else
                    core.Navigate(HomeUrl);
                return await BeforeCancellation(loaded.Task, token);
            }
            finally
            {
                if (view == opened)
                {
                    core.DOMContentLoaded -= domReady;
                    core.NavigationCompleted -= complete;
                }
            }
        }

        private static async Task<T> BeforeCancellation<T>(Task<T> operation, CancellationToken token)
        {
            await BeforeCancellation((Task)operation, token);
            return await operation;
        }

        private static async Task BeforeCancellation(Task operation, CancellationToken token)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => cancelled.TrySetResult(true)))
            {
                if (await Task.WhenAny(operation, cancelled.Task) != operation)
                {
                    // A cancelled WebView call can finish while its controller is being retired.
                    ObserveFault(operation);
                    token.ThrowIfCancellationRequested();
                }
            }
            await operation;
            token.ThrowIfCancellationRequested();
        }

        private static void ObserveFault(Task operation)
        {
            operation.ContinueWith(task => GC.KeepAlive(task.Exception), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private static BilibiliFeedResult Unavailable()
        {
            return new BilibiliFeedResult(BilibiliFeedStatus.Unavailable, "暂时无法读取 B 站桌面推荐或确认登录状态。");
        }

        public void Reset()
        {
            mount.Dispatcher.VerifyAccess();
            if (disposed)
                return;
            var previous = session;
            session = new CancellationTokenSource();
            previous.Cancel();
            previous.Dispose();
            ClearFeed();
        }

        public void SuspendPage()
        {
            mount.Dispatcher.VerifyAccess();
            ClosePage();
        }

        private void ClearFeed()
        {
            accountKey = null;
            seen.Clear();
            ClosePage();
        }

        private void ClosePage()
        {
            var closing = view;
            view = null;
            if (closing == null)
                return;
            surface.Children.Remove(closing);
            mount.Children.Remove(surface);
            closing.Dispose();
        }

        public void Dispose()
        {
            if (disposed)
                return;
            Reset();
            disposed = true;
            session.Dispose();
            account.Dispose();
        }

        private sealed class FeedPage
        {
            public bool Blocked { get; set; }
        public bool FeedPresent { get; set; }
            public FeedCard[] Cards { get; set; }
        }

        private sealed class FeedCard
        {
            public string Url { get; set; }
            public string Title { get; set; }
            public string CoverUrl { get; set; }
        }
    }
}
