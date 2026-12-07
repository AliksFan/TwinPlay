using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private const int ShortPreloadTimeoutSeconds = 60;
        private readonly Dictionary<string, ShortPreload> shortPreloads = new Dictionary<string, ShortPreload>(StringComparer.Ordinal);
        private ShortPreload loadingShortPreload;
        private string openingShortUrl;
        private ShortOpeningPath shortOpeningPath;
        private double shortFallbackAt;
        private Task shortHandoffPending;
        private bool shortForegroundDecoded;
        private bool shortForegroundPresented;
        private bool shortForegroundRevealed;
        public event Action ShortForegroundReady;

        private enum ShortOpeningPath { Cold, InFlight, Warm }

        private sealed class ShortPreload
        {
            public readonly ShortWork Work;
            public BilibiliBrowser Bilibili;
            public DouyinPlayer Douyin;
            public ulong Stamp;
            public bool Attempted;
            public CancellationTokenSource Loading;
            public double ExpiresAt;
            public Task Pending;

            public ShortPreload(ShortWork work) { Work = work; }
            public FrameworkElement View { get { return Bilibili != null ? Bilibili.View : Douyin.View; } }
            public ulong NavigationStamp { get { return Bilibili != null ? Bilibili.NavigationStamp : (ulong)Douyin.NavigationStamp; } }
            public bool Ready { get { return Stamp != 0 && Stamp == NavigationStamp; } }
            public bool CanTakeInFlight
            {
                get
                {
                    return Stamp == 0 && Loading != null && !Loading.IsCancellationRequested &&
                        PlaybackState.Now < ExpiresAt &&
                        (Bilibili != null ? Bilibili.Error == null : Douyin != null && Douyin.Error == null);
                }
            }
        }

        public bool CanBeginShortPreload
        {
            get
            {
                return IsShortVideo && (web == null || !web.Settings) &&
                    (state.Viewing.Short.Work == null || shortForegroundDecoded ||
                        openingShortUrl != null && PlaybackState.Now - webOpening >= 12);
            }
        }

        public void SetShortPreloadWorks(IEnumerable<ShortWork> works)
        {
            string current = IsShortVideo && state.Viewing.Short.Work != null ? state.Viewing.Short.Work.Url : null;
            var remaining = new HashSet<string>(StringComparer.Ordinal);
            foreach (var work in works)
            {
                if (!IsShortVideo || work.Url == current || !remaining.Add(work.Url))
                    continue;
                if (!shortPreloads.ContainsKey(work.Url))
                    shortPreloads.Add(work.Url, new ShortPreload(work));
            }
            foreach (var entry in shortPreloads.Values.Where(entry => !remaining.Contains(entry.Work.Url)).ToArray())
                RemoveShortPreload(entry);
            foreach (var entry in shortPreloads.Values.Where(entry => entry.Stamp != 0 && !entry.Ready))
                ReleaseShortPreload(entry);
            PumpShortPreloads();
        }

        public void InvalidateShortPreloadPlatform(ShortPlatform platform)
        {
            foreach (var entry in shortPreloads.Values.Where(entry => entry.Work.Platform == platform ||
                platform == ShortPlatform.Bilibili && entry.Work.Platform == ShortPlatform.Bangumi))
            {
                ReleaseShortPreload(entry);
                entry.Attempted = false;
            }
            PumpShortPreloads();
        }

        private void ReleaseShortPreload(ShortPreload entry)
        {
            if (entry.Loading != null)
                entry.Loading.Cancel();
            if (entry.Bilibili != null || entry.Douyin != null)
            {
                surface.Children.Remove(entry.View);
                if (entry.Bilibili != null)
                    entry.Bilibili.Dispose();
                else
                    entry.Douyin.Dispose();
            }
            entry.Bilibili = null;
            entry.Douyin = null;
            entry.Stamp = 0;
        }

        private void RemoveShortPreload(ShortPreload entry)
        {
            shortPreloads.Remove(entry.Work.Url);
            ReleaseShortPreload(entry);
        }

        private ShortPreload TakeShortPreload(ShortWork work)
        {
            ShortPreload entry;
            if (work == null || !shortPreloads.TryGetValue(work.Url, out entry))
                return null;
            if (!entry.Ready && !entry.CanTakeInFlight)
            {
                RemoveShortPreload(entry);
                return null;
            }
            shortPreloads.Remove(work.Url);
            // Transfer ownership before waking the pump. Its pending browser call can finish,
            // but its continuation can no longer publish readiness or dispose this view.
            var loading = entry.Loading;
            entry.Loading = null;
            if (loading != null)
                loading.Cancel();
            return entry;
        }

        private async void PumpShortPreloads()
        {
            if (loadingShortPreload != null || !CanBeginShortPreload)
                return;
            var entry = shortPreloads.Values.FirstOrDefault(candidate => !candidate.Attempted);
            if (entry == null)
                return;
            loadingShortPreload = entry;
            entry.Attempted = true;
            var lifetime = entry.Loading = new CancellationTokenSource();
            double start = PlaybackState.Now;
            entry.ExpiresAt = start + ShortPreloadTimeoutSeconds;
            lifetime.CancelAfter(TimeSpan.FromSeconds(ShortPreloadTimeoutSeconds));
            var deadline = Task.Delay(Timeout.Infinite, lifetime.Token);
            RoomLog.Write("SHORT_PRELOAD_START url=" + entry.Work.Url);
            try
            {
                Task opening;
                if (entry.Work.Platform != ShortPlatform.Douyin)
                {
                    entry.Bilibili = new BilibiliBrowser(watchInput: true, shortVideo: true);
                    MountShortPreload(entry.View);
                    opening = entry.Bilibili.OpenAsync(entry.Work.ToBilibiliSource());
                }
                else
                {
                    DouyinWork work;
                    if (!DouyinWork.TryParse(entry.Work.DouyinId, out work))
                        return;
                    entry.Douyin = new DouyinPlayer();
                    MountShortPreload(entry.View);
                    opening = entry.Douyin.OpenAsync(work);
                }
                entry.Pending = opening;
                if (await Task.WhenAny(opening, deadline) != opening || lifetime.IsCancellationRequested)
                    return;
                await opening;
                while (HasShortPreloadView(entry) && !deadline.IsCompleted)
                {
                    if (CanBeginShortPreload)
                    {
                        ulong stamp = entry.NavigationStamp;
                        var sampling = ReadShortPreloadFrame(entry);
                        entry.Pending = sampling;
                        if (await Task.WhenAny(sampling, deadline) != sampling || lifetime.IsCancellationRequested ||
                            !HasShortPreloadView(entry))
                            return;
                        int frames = await sampling;
                        if (frames > 0 && stamp != 0 && stamp == entry.NavigationStamp)
                        {
                            entry.Stamp = stamp;
                            RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                                "SHORT_PRELOAD_READY url={0} frames={1} elapsedMs={2:F0}", entry.Work.Url, frames,
                                (PlaybackState.Now - start) * 1000));
                            return;
                        }
                        if (entry.Bilibili != null && entry.Bilibili.Error != null || entry.Douyin != null && entry.Douyin.Error != null)
                            return;
                    }
                    await Task.WhenAny(Task.Delay(140), deadline);
                }
            }
            finally
            {
                if (entry.Loading == lifetime)
                {
                    entry.Loading = null;
                    if (entry.Stamp == 0 && HasShortPreloadView(entry))
                    {
                        RoomLog.Write("SHORT_PRELOAD_UNAVAILABLE url=" + entry.Work.Url);
                        ReleaseShortPreload(entry);
                    }
                }
                lifetime.Cancel();
                lifetime.Dispose();
                loadingShortPreload = null;
                PumpShortPreloads();
            }
        }

        private bool HasShortPreloadView(ShortPreload entry)
        {
            return entry.Bilibili != null || entry.Douyin != null;
        }

        private void MountShortPreload(FrameworkElement view)
        {
            // Keep the native browser visible to its renderer. The parent HWND clips this child
            // outside the window, and the same WebView stays attached when the work is selected.
            view.Width = 1260;
            view.Height = 760;
            view.Margin = new Thickness(-10000, 0, 0, 0);
            view.HorizontalAlignment = HorizontalAlignment.Left;
            view.VerticalAlignment = VerticalAlignment.Top;
            view.IsEnabled = false;
            surface.Children.Add(view);
        }

        private async Task<int> ReadShortPreloadFrame(ShortPreload entry)
        {
            if (entry.Bilibili != null)
            {
                var sample = await entry.Bilibili.StepAsync(0, false, 0, false, muted: true, warm: true);
                return sample != null && sample.Ready && !sample.Mismatch && sample.Access == null &&
                    !sample.MissingPart && !sample.InvalidIdentity && sample.Cid > 0 && sample.Width > 0 && sample.Height > 0
                    ? sample.Frames : 0;
            }
            var douyinSample = await entry.Douyin.StepAsync(0, false, 0, muted: true, warm: true);
            return douyinSample != null && douyinSample.Ready && !douyinSample.Mismatch &&
                douyinSample.WorkId == entry.Work.DouyinId ? douyinSample.Frames : 0;
        }

        private void TrackShortOpening(ShortPreload prepared)
        {
            var work = IsShortVideo ? state.Viewing.Short.Work : null;
            openingShortUrl = work == null ? null : work.Url;
            shortOpeningPath = prepared == null ? ShortOpeningPath.Cold :
                prepared.Stamp != 0 ? ShortOpeningPath.Warm : ShortOpeningPath.InFlight;
            shortFallbackAt = shortOpeningPath == ShortOpeningPath.InFlight ? prepared.ExpiresAt : webOpening + 6;
            shortHandoffPending = prepared == null ? null : prepared.Pending;
            shortForegroundDecoded = shortForegroundPresented = false;
            shortForegroundRevealed = prepared == null;
            if (openingShortUrl != null)
                RoomLog.Write("SHORT_OPEN selection=" + state.Viewing.Short.Selection + " path=" +
                    shortOpeningPath.ToString().ToLowerInvariant() + " url=" + openingShortUrl);
        }

        private bool ShouldRetryShortCold(bool failed)
        {
            return shortOpeningPath != ShortOpeningPath.Cold && !shortForegroundDecoded &&
                (failed || PlaybackState.Now >= shortFallbackAt);
        }

        private bool ShortHandoffPending
        {
            get { return shortHandoffPending != null && !shortHandoffPending.IsCompleted; }
        }

        private void ObserveShortForeground(FrameworkElement view, int decoded, int presented)
        {
            if (!IsShortVideo || openingShortUrl == null || decoded <= 0)
                return;
            if (!shortForegroundRevealed)
            {
                view.ClearValue(FrameworkElement.WidthProperty);
                view.ClearValue(FrameworkElement.HeightProperty);
                view.ClearValue(FrameworkElement.MarginProperty);
                view.ClearValue(FrameworkElement.HorizontalAlignmentProperty);
                view.ClearValue(FrameworkElement.VerticalAlignmentProperty);
                shortForegroundRevealed = true;
            }
            else if (!shortForegroundPresented && presented > 0 && view.IsVisible)
            {
                shortForegroundPresented = true;
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "SHORT_FIRST_FRAME selection={0} path={1} decoded={2} presented={3} elapsedMs={4:F0} url={5}",
                    state.Viewing.Short.Selection, shortOpeningPath.ToString().ToLowerInvariant(), decoded, presented,
                    (PlaybackState.Now - webOpening) * 1000, openingShortUrl));
            }
            if (!shortForegroundDecoded)
            {
                shortForegroundDecoded = true;
                PumpShortPreloads();
                var ready = ShortForegroundReady;
                if (ready != null)
                    ready();
            }
        }
    }
}
