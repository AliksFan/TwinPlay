using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal static class BilibiliShortFeedProbe
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        [STAThread]
        public static void Main(string[] args)
        {
            var app = new Application();
            var mount = new Grid();
            var window = new Window
            {
                Title = "TwinPlay · B 站独立验收", Width = 1260, Height = 820,
                ShowActivated = false, ShowInTaskbar = args[0] == "login", Content = mount
            };
            window.Loaded += async delegate
            {
                var exit = 0;
                object evidence;
                try
                {
                    if (args[0] == "login")
                    {
                        BilibiliLoginWindow.Show(window);
                        using (var account = new BilibiliAccountProbe(mount))
                            evidence = new { account = (await account.ReadAsync()).Outcome };
                    }
                    else if (args[0] == "feed") evidence = await FeedAsync(mount);
                    else if (args[0] == "play") evidence = await PlayAsync(window, mount, args[2]);
                    else evidence = await ScoutAsync(mount, args[2]);
                }
                catch (Exception error)
                {
                    exit = 1;
                    evidence = new { error = error.GetType().Name, message = error.Message };
                }
                File.WriteAllText(args[1], Json.Serialize(new { pid = Process.GetCurrentProcess().Id, evidence }));
                app.Shutdown(exit);
            };
            Environment.ExitCode = app.Run(window);
        }

        private static async Task<object> FeedAsync(Panel mount)
        {
            using (var feed = new BilibiliShortFeed(mount))
            {
                var unsupported = await feed.NextAsync("story", null, CancellationToken.None);
                bool cancelled = false;
                try { await feed.NextAsync(BilibiliShortFeed.Recommended, null, new CancellationToken(true)); }
                catch (OperationCanceledException) { cancelled = true; }
                var first = await feed.NextAsync(BilibiliShortFeed.Recommended, null, CancellationToken.None);
                object run;
                if (first.Status == BilibiliFeedStatus.LoginRequired)
                {
                    using (var anonymous = new BilibiliShortFeed(mount, true))
                        run = await ReadFeedAsync(anonymous, null);
                }
                else
                {
                    run = await ReadFeedAsync(feed, first);
                }
                return new { regularStatus = first.Status.ToString(), unsupported = unsupported.Status.ToString(), cancelled, run };
            }
        }

        private static async Task<object> ReadFeedAsync(BilibiliShortFeed feed, BilibiliFeedResult first)
        {
            var elapsed = Stopwatch.StartNew();
            var works = new List<object>();
            var unique = new HashSet<string>(StringComparer.Ordinal);
            EpisodeSource current = null;
            string lastStatus = null;
            for (int attempt = 0; attempt < 14; attempt++)
            {
                var next = attempt == 0 && first != null ? first :
                    await feed.NextAsync(BilibiliShortFeed.Recommended, current, CancellationToken.None);
                lastStatus = next.Status.ToString();
                if (next.Status != BilibiliFeedStatus.Ready)
                    break;
                EpisodeSource replay;
                if (!unique.Add(next.Source.Url) || !EpisodeSource.TryBilibili(next.Source.Url, out replay) ||
                    replay.Bvid != next.Source.Bvid || replay.Part != next.Source.Part)
                    throw new InvalidOperationException("The feed returned a duplicate or unstable locator.");
                current = next.Source;
                works.Add(new { url = current.Url, bvid = current.Bvid, part = current.Part, ms = elapsed.ElapsedMilliseconds });
            }
            return new { works, count = unique.Count, lastStatus };
        }

        private static async Task<object> PlayAsync(Window owner, Grid mount, string url)
        {
            EpisodeSource source;
            if (!EpisodeSource.TryBilibili(url, out source))
                throw new ArgumentException("An official work URL is required.");
            using (var player = new BilibiliBrowser(watchInput: true))
            {
                mount.Children.Add(player.View);
                await player.OpenAsync(source);
                var clock = Stopwatch.StartNew();
                var frames = new List<object>();
                BilibiliSample last = null;
                while (clock.Elapsed < TimeSpan.FromSeconds(28))
                {
                    last = await player.StepAsync(frames.Count == 0 ? 0 : frames.Count * 0.25, true, 1, false, muted: true);
                    if (last != null && last.Ready)
                    {
                        frames.Add(new { last.Position, last.Cid, last.EpisodeId, last.Width, last.Height, last.Paused });
                        if (frames.Count >= 12)
                            break;
                    }
                    if (player.Error != null || last != null && (last.Mismatch || last.MissingPart || last.Access != null))
                        break;
                    await Task.Delay(250);
                }
                if (frames.Count == 0 || last == null || last.Position <= 0.4)
                    return new { url = source.Url, frames, access = last == null ? null : last.Access, error = player.Error };

                var core = ((WebView2)player.View).CoreWebView2;
                var decoded = await core.ExecuteScriptAsync("window.player?.mediaElement?.()?.getVideoPlaybackQuality?.()?.totalVideoFrames");
                var capabilities = await player.ReadInteractionsAsync();
                var danmakuEvidence = await core.ExecuteScriptAsync(@"(() => {
                    const canvas = document.querySelector('#bilibili-player canvas.bpx-player-row-dm-wrap');
                    const nodes = document.querySelectorAll('#bilibili-player .bpx-player-row-dm-wrap, #bilibili-player .bili-danmaku-x-dm').length;
                    const segments = performance.getEntriesByType('resource').filter(e => new URL(e.name).pathname.includes('/dm/web/seg.so')).length;
                    return { nodes, segments, canvas: canvas?.width > 0 };
                })()");
                var initialDanmaku = last.Danmaku;
                bool? toggleDanmaku = null;
                if (initialDanmaku.HasValue)
                {
                    var changed = await player.EditDanmakuAsync("enabled", !initialDanmaku.Value);
                    var restored = await player.EditDanmakuAsync("enabled", initialDanmaku.Value);
                    toggleDanmaku = changed && restored;
                }
                var seekPosition = Math.Min(5, last.Duration / 2);
                BilibiliSample paused = null;
                for (int attempt = 0; attempt < 12; attempt++)
                {
                    paused = await player.StepAsync(seekPosition, false, 2, false, muted: true);
                    if (paused != null && paused.Paused && !paused.Seeking && Math.Abs(paused.Position - seekPosition) < 0.3) break;
                    await Task.Delay(240);
                }
                var official = await CheckOfficialWindowAsync(owner, source, capabilities);
                return new
                {
                    url = source.Url, player.RuntimeVersion, actualPath = new Uri(core.Source).PathAndQuery, frames, decoded,
                    capabilities, official, seekPosition, initialDanmaku, toggleDanmaku,
                    danmaku = Json.DeserializeObject(danmakuEvidence),
                    pauseSeekPassed = paused != null && paused.Paused && !paused.Seeking && Math.Abs(paused.Position - seekPosition) < 0.3
                };
            }
        }

        private static async Task<object> CheckOfficialWindowAsync(Window owner, EpisodeSource source, BilibiliInteractions capabilities)
        {
            if (capabilities == null || !capabilities.Comments)
                return null;
            var official = BilibiliInteractionWindow.Show(owner, source, BilibiliInteractionAction.Comments);
            if (official == null) return null;
            try
            {
                var panel = (DockPanel)official.Content;
                var view = (WebView2)panel.Children[1];
                var status = (TextBlock)panel.Children[0];
                for (int attempt = 0; attempt < 30 && status.Visibility == Visibility.Visible; attempt++)
                    await Task.Delay(500);
                var core = view.CoreWebView2;
                if (core == null || !source.MatchesUrl(core.Source)) return new { status = status.Text };
                const string measureComments = @"(() => {
                    const host = document.querySelector('bili-comments');
                    const root = host?.shadowRoot;
                    const walk = (node, depth) => {
                        if (!node || depth > 5) return 0;
                        let count = node.querySelectorAll('bili-comment-thread-renderer,bili-comment-renderer').length;
                        for (const child of node.querySelectorAll('*')) if (child.shadowRoot) count += walk(child.shadowRoot,depth+1);
                        return count;
                    };
                    return { present: !!host, nodes: root?.childElementCount || 0, replyElements: walk(root,0), scrolled: scrollY > 0 };
                })()";
                Dictionary<string, object> comments = null;
                for (int attempt = 0; attempt < 18; attempt++)
                {
                    comments = Json.Deserialize<Dictionary<string, object>>(await core.ExecuteScriptAsync(measureComments));
                    if (comments != null && Convert.ToInt32(comments["replyElements"]) > 0)
                        break;
                    await Task.Delay(350);
                }
                var entries = new Dictionary<string, bool>();
                foreach (BilibiliInteractionAction action in Enum.GetValues(typeof(BilibiliInteractionAction)))
                    entries.Add(action.ToString(), await BilibiliInteractions.LocateAsync(core, source, action) == "true");
                return new
                {
                    opened = status.Visibility == Visibility.Collapsed, actualPath = new Uri(core.Source).PathAndQuery,
                    notice = status.Visibility == Visibility.Visible ? status.Text : null, comments, entries
                };
            }
            finally { official.Close(); }
        }

        private static async Task<object> ScoutAsync(Panel mount, string url)
        {
            var view = new WebView2();
            mount.Children.Add(view);
            try
            {
                await view.EnsureCoreWebView2Async(await BilibiliBrowser.GetEnvironmentAsync());
                var core = view.CoreWebView2;
                core.IsMuted = true;
                core.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs e) { e.Handled = true; };
                var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                core.NavigationCompleted += delegate(object sender, CoreWebView2NavigationCompletedEventArgs e)
                {
                    completed.TrySetResult(e.HttpStatusCode);
                };
                core.Navigate(url);
                var http = await Task.WhenAny(completed.Task, Task.Delay(18000)) == completed.Task ? completed.Task.Result : 0;
                await Task.Delay(4200);
                var first = await core.ExecuteScriptAsync(ScoutScript);
                await core.ExecuteScriptAsync("window.scrollBy(0, Math.max(innerHeight, 600) * 2)");
                await Task.Delay(3500);
                var afterScroll = await core.ExecuteScriptAsync(ScoutScript);
                return new
                {
                    http, runtime = core.Environment.BrowserVersionString,
                    first = Json.DeserializeObject(first), afterScroll = Json.DeserializeObject(afterScroll)
                };
            }
            finally { mount.Children.Remove(view); view.Dispose(); }
        }

        private const string ScoutScript = @"(() => {
            const count = selector => document.querySelectorAll(selector).length;
            const links = Array.from(document.querySelectorAll('a[href]'), a => a.pathname);
            const classes = Array.from(document.querySelectorAll('[class]'), e => Array.from(e.classList)).flat();
            const work = [...new Set(links.filter(path => /^\/video\/BV[A-Za-z0-9]{10}\/?$/.test(path)))];
            const comments = document.querySelector('bili-comments,bili-comment,#commentapp');
            return { origin: location.origin, path: location.pathname, title: document.title.slice(0,100),
                locationPart: new URLSearchParams(location.search).get('p'),
                workCount: work.length, works: work.slice(0,28), scroll: [scrollY,innerHeight,document.scrollingElement.scrollHeight],
                classes: [...new Set(classes.filter(x => /rcmd|feed-card|roll-btn|refresh|load-more|(^|-)story($|-)|video-like|video-coin|video-fav|follow-btn|comment|dm-switch/.test(x)))].slice(0,120),
                cards: count('.feed-card'), recommended: count('.is-rcmd'), toolbar: count('.video-toolbar-container'),
                commentsTag: comments?.tagName, commentsChildren: !!comments?.shadowRoot?.childElementCount,
                commentHosts: Array.from(document.querySelectorAll('bili-comments,bili-comment,#commentapp,#comment,#comment-module,.reply-module')).map(n=>[n.tagName,n.id]) };
        })()";
    }
}
