using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace TwinPlay
{
    internal enum DouyinChannel { Recommend, Following, Nearby, Featured }

    internal enum DouyinFeedStatus
    {
        Ready, LoginRequired, CityRequired, Unavailable, Empty, Failed, Busy, Canceled
    }

    internal sealed class DouyinFeedResult
    {
        public readonly DouyinFeedStatus Status;
        public readonly DouyinWork Work;
        public readonly string Message;

        public DouyinFeedResult(DouyinFeedStatus status, string message, DouyinWork work = null)
        {
            Status = status;
            Work = work;
            Message = message;
        }
    }

    internal sealed class DouyinFeed : IDisposable
    {
        private readonly DouyinWebView browser = new DouyinWebView("抖音官方频道",
            uri => DouyinWork.IsOfficial(uri, "www.douyin.com"));
        private readonly Dictionary<DouyinChannel, HashSet<string>> returned =
            new Dictionary<DouyinChannel, HashSet<string>>();
        private DouyinChannel? channel;
        private string accountMarker;
        private bool refreshBeforeNext;
        private bool fetching;
        private bool disposed;
        private int generation;

        public FrameworkElement View { get { return browser.View; } }
        public string Error { get { return browser.Error; } }

        // Only channels whose works can be identified and opened by a follower are offered for rotation.
        public static bool SupportsRotation(DouyinChannel source)
        {
            return source == DouyinChannel.Featured || source == DouyinChannel.Recommend || source == DouyinChannel.Following;
        }

        public Task<bool> OpenAsync(DouyinChannel source)
        {
            if (disposed)
                return Task.FromResult(false);
            string path;
            switch (source)
            {
                case DouyinChannel.Recommend: path = "/?recommend=1&from_nav=1"; break;
                case DouyinChannel.Following: path = "/follow"; break;
                case DouyinChannel.Nearby: path = "/nearby"; break;
                case DouyinChannel.Featured: path = "/jingxuan"; break;
                default: throw new ArgumentOutOfRangeException("source");
            }
            channel = source;
            generation++;
            refreshBeforeNext = false;
            return browser.NavigateAsync("https://www.douyin.com" + path);
        }

        public void InvalidateSession()
        {
            if (disposed || !channel.HasValue || !IsPersonal(channel.Value))
                return;
            generation++;
            ResetPersonalCursors();
            refreshBeforeNext = true;
        }

        public async Task<DouyinFeedResult> NextAsync(CancellationToken cancellationToken = default(CancellationToken),
            bool consume = true, string currentWorkId = null)
        {
            if (disposed || cancellationToken.IsCancellationRequested)
                return Canceled();
            if (!channel.HasValue)
                return new DouyinFeedResult(DouyinFeedStatus.Unavailable, "请先打开抖音频道。");
            if (fetching)
                return new DouyinFeedResult(DouyinFeedStatus.Busy, "正在获取抖音作品。");

            fetching = true;
            var revision = generation;
            var source = channel.Value;
            DouyinFeedPage page = null;
            string active = null;
            var activeSince = DateTime.UtcNow;
            var lastWheel = DateTime.MinValue;
            var attempts = 0;
            try
            {
                if (refreshBeforeNext)
                {
                    var navigating = OpenAsync(source);
                    revision = generation;
                    await navigating;
                }
                var seen = Cursor(source);
                var deadline = DateTime.UtcNow.AddSeconds(23);
                do
                {
                    if (!IsCurrent(revision, cancellationToken))
                        return Canceled();
                    if (source == DouyinChannel.Nearby && browser.StatusCode == 404)
                        return new DouyinFeedResult(DouyinFeedStatus.Unavailable, "当前抖音桌面页面没有这个同城入口。");
                    if (browser.Error != null)
                        return new DouyinFeedResult(DouyinFeedStatus.Failed, browser.Error);
                    page = await browser.ReadAsync<DouyinFeedPage>(new
                    {
                        action = "feed", channel = source.ToString(), exclude = currentWorkId == null ? seen :
                            System.Linq.Enumerable.Concat(seen, new[] { currentWorkId })
                    });
                    if (!IsCurrent(revision, cancellationToken))
                        return Canceled();
                    if (page != null)
                    {
                        if (page.CityRequired)
                            return new DouyinFeedResult(DouyinFeedStatus.CityRequired, "请在抖音官方页面选择城市。");
                        if (page.LoginRequired)
                        {
                            if (IsPersonal(source))
                            {
                                ResetPersonalCursors();
                                refreshBeforeNext = true;
                            }
                            return new DouyinFeedResult(DouyinFeedStatus.LoginRequired, "请在抖音官方页面登录后重试。");
                        }
                        if (page.Unavailable)
                            return new DouyinFeedResult(DouyinFeedStatus.Unavailable, "当前桌面页面没有可用于同看的抖音频道作品。");
                        if (IsPersonal(source) && !string.IsNullOrEmpty(page.AccountMarker) && accountMarker != page.AccountMarker)
                        {
                            if (accountMarker != null)
                            {
                                ResetPersonalCursors();
                                seen = Cursor(source);
                                active = null;
                                lastWheel = DateTime.MinValue;
                                accountMarker = page.AccountMarker;
                                continue;
                            }
                            accountMarker = page.AccountMarker;
                        }
                        DouyinWork work;
                        if (SupportsRotation(source) && page.Matches && DouyinWork.TryParse(page.WorkId, out work) &&
                            work.Id != currentWorkId && !seen.Contains(work.Id))
                        {
                            if (consume)
                                seen.Add(work.Id);
                            return new DouyinFeedResult(DouyinFeedStatus.Ready, null, work);
                        }
                        if (page.Matches && page.ActiveId != null)
                        {
                            var now = DateTime.UtcNow;
                            if (active != page.ActiveId)
                            {
                                active = page.ActiveId;
                                activeSince = now;
                                attempts = 0;
                            }
                            if (attempts < 2 && (active == currentWorkId || seen.Contains(active) || now - activeSince > TimeSpan.FromSeconds(3)) &&
                                now - lastWheel > TimeSpan.FromSeconds(2.5) &&
                                await browser.ScrollFeedAsync(source, page.ScrollX, page.ScrollY))
                            {
                                attempts++;
                                lastWheel = now;
                            }
                        }
                    }
                    await Task.Delay(350, cancellationToken);
                } while (DateTime.UtcNow < deadline);
            }
            catch (OperationCanceledException) { return Canceled(); }
            finally { fetching = false; }

            if (page != null && !SupportsRotation(source))
                return new DouyinFeedResult(DouyinFeedStatus.Unavailable, "该抖音频道尚未通过同看验证。");
            return page != null && page.Matches
                ? new DouyinFeedResult(DouyinFeedStatus.Empty, "抖音暂未提供下一条可同看的作品，可以重试。")
                : new DouyinFeedResult(DouyinFeedStatus.Failed, "抖音频道未完成加载，可以重试。");
        }

        public void Commit(DouyinChannel source, string id) { Cursor(source).Add(id); }

        private HashSet<string> Cursor(DouyinChannel source)
        {
            HashSet<string> cursor;
            if (!returned.TryGetValue(source, out cursor))
                returned.Add(source, cursor = new HashSet<string>(StringComparer.Ordinal));
            return cursor;
        }

        private static bool IsPersonal(DouyinChannel source)
        {
            return source == DouyinChannel.Recommend || source == DouyinChannel.Following;
        }

        private void ResetPersonalCursors()
        {
            returned.Remove(DouyinChannel.Recommend);
            returned.Remove(DouyinChannel.Following);
            accountMarker = null;
        }

        private bool IsCurrent(int revision, CancellationToken token)
        {
            return !disposed && revision == generation && !token.IsCancellationRequested;
        }

        private static DouyinFeedResult Canceled()
        {
            return new DouyinFeedResult(DouyinFeedStatus.Canceled, "抖音取片请求已失效。");
        }

        public void Dispose()
        {
            disposed = true;
            browser.Dispose();
        }
    }

    internal sealed class DouyinFeedPage
    {
        public bool Matches { get; set; }
        public bool LoginRequired { get; set; }
        public bool CityRequired { get; set; }
        public bool Unavailable { get; set; }
        public string AccountMarker { get; set; }
        public string WorkId { get; set; }
        public string ActiveId { get; set; }
        public int ScrollX { get; set; }
        public int ScrollY { get; set; }
    }
}
