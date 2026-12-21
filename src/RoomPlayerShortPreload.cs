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
        private const double ShortPreloadBufferGoal = 2.5;
        private const double ShortPreloadSlowAfter = 2;
        private readonly List<string> shortPreloadOrder = new List<string>();
        private readonly HashSet<ShortPreload> loadingShortPreloads = new HashSet<ShortPreload>();
        private double shortForegroundBufferHealthyAt;
        private double shortPresentedAt;
        private double shortPresentedPosition;
        private bool shortPlayWindowLogged;
        private bool shortTransitionOwnsBackdrop;
        private string openingShortUrl;
        private ShortOpeningPath shortOpeningPath;
        private double shortFallbackAt;
        private Task shortHandoffPending;
        private bool shortForegroundReadyNotified;
        private bool shortForegroundPresented;
        private bool shortForegroundRevealed;
        private double shortSelectionOpening;
        private long openingShortSelection;
        private FrameworkElement shortBackdropView;
        private IDisposable shortBackdrop;
        private string lastShortOpeningStage;
        private int shortFallbackProgress;
        private string shortHandoffRoute;
        public event Action ShortForegroundReady;
        public event Action<long, ShortWork> ShortFramePresented;

        public bool HasPresentedShortFrame(long selection)
        {
            return IsShortVideo && shortForegroundPresented && state.Viewing.Short.Selection == selection;
        }

        public void SetShortTransitionOwnsBackdrop(bool ownsBackdrop)
        {
            shortTransitionOwnsBackdrop = ownsBackdrop;
            if (ownsBackdrop)
                ReleaseShortBackdrop();
        }

        private double ShortOpeningSampleInterval
        {
            get { return IsShortVideo && !shortForegroundPresented ? .05 : .18; }
        }

        private enum ShortOpeningPath { Cold, InFlight, Warm, History, Resume }

        private sealed class ShortPreload
        {
            public readonly ShortWork Work;
            public BilibiliBrowser Bilibili;
            public DouyinPlayer Douyin;
            public ulong Stamp;
            public bool Attempted;
            public bool FromHistory;
            public bool FromSoloResume;
            public bool ArtworkRequested;
            public double StartedAt;
            public double RetryAt;
            public CancellationTokenSource Loading;
            public double ExpiresAt;
            public Task Pending;

            public ShortPreload(ShortWork work) { Work = work; }
            public FrameworkElement View { get { return Bilibili != null ? Bilibili.View : Douyin.View; } }
            public ulong NavigationStamp { get { return Bilibili != null ? Bilibili.NavigationStamp : (ulong)Douyin.NavigationStamp; } }
            public bool Ready
            {
                get
                {
                    return Stamp != 0 && (Bilibili != null ? Bilibili.Error == null : Douyin != null && Douyin.Error == null) &&
                        Stamp == NavigationStamp;
                }
            }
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
                return (inRoom || !shortMemoryPressure) && IsShortVideo && (web == null || !web.Settings) &&
                    (state.Viewing.Short.Work == null || !playbackFailed && shortForegroundPresented &&
                        (!state.Playing || PlaybackState.Now - shortForegroundBufferHealthyAt <= .45));
            }
        }

        private int ShortForwardLimit { get { return inRoom ? 5 : 3; } }

        private bool CanPrimeNextShort
        {
            get
            {
                // Start the nearest known successor during the push. If it is selected,
                // it takes over the same navigation and media request.
                return (inRoom || !shortMemoryPressure) && shortSlide != null && !holdingForSolo && !shortForegroundPresented &&
                    !playbackFailed && openingShortUrl != null && IsShortVideo &&
                    (web == null || !web.Settings && webAccess == null) &&
                    PlaybackState.Now - webOpening < .7;
            }
        }

        public void SetShortPreloadWorks(IEnumerable<ShortWork> works)
        {
            string current = IsShortVideo && state.Viewing.Short.Work != null ? state.Viewing.Short.Work.Url : null;
            var wanted = IsShortVideo
                ? works.Where(work => work != null && work.Url != current && !IsShortBehind(work.Url))
                    .GroupBy(work => work.Url, StringComparer.Ordinal).Select(group => group.First())
                    .Take(ShortForwardLimit).ToArray()
                : new ShortWork[0];
            var remaining = new HashSet<string>(wanted.Select(work => work.Url), StringComparer.Ordinal);
            MoveShortPreloadsBehindCursor();
            foreach (var entry in shortPreloads.Values.Where(entry => !remaining.Contains(entry.Work.Url)).ToArray())
                RemoveShortPreload(entry);
            foreach (var entry in shortPreloads.Values.Where(entry => entry.Stamp != 0 && !entry.Ready))
                ReleaseShortPreload(entry);
            shortPreloadOrder.Clear();
            foreach (var work in wanted)
            {
                if (!shortPreloads.ContainsKey(work.Url))
                    shortPreloads.Add(work.Url, RemoveShortHistoryView(work.Url) ?? new ShortPreload(work));
                shortPreloadOrder.Add(work.Url);
            }
            PruneShortHistoryViews();
            PumpShortPreloads();
        }

        private static bool ShortUsesPlatform(ShortWork work, ShortPlatform platform)
        {
            return work.Platform == platform || platform == ShortPlatform.Bilibili && work.Platform == ShortPlatform.Bangumi;
        }

        public void InvalidateShortPreloadPlatform(ShortPlatform platform)
        {
            DropSoloShortPlatform(platform);
            ClearShortArtwork(platform);
            ClearShortHistoryViews(platform);
            if (shortBackdrop != null &&
                (platform == ShortPlatform.Bilibili ? shortBackdrop is BilibiliBrowser : shortBackdrop is DouyinPlayer))
                ReleaseShortBackdrop();
            foreach (var entry in shortPreloads.Values.Where(entry => ShortUsesPlatform(entry.Work, platform)))
            {
                ReleaseShortPreload(entry);
                entry.Attempted = false;
                entry.RetryAt = 0;
            }
        }

        private void UpdateShortPreloadBudget()
        {
            if (CanBeginShortPreload || CanPumpStartupShort)
            {
                NotifyShortForegroundReady();
                RequestShortPreviewArtwork(shortForwardPreview);
                RequestShortPreviewArtwork(shortBackPreview);
                PumpShortPreloads();
                return;
            }
            if (PlaybackState.Now - Math.Max(webOpening, shortForegroundBufferHealthyAt) < .7)
                return;
            foreach (var entry in loadingShortPreloads.ToArray())
            {
                if (entry.Loading == null || entry.Loading.IsCancellationRequested)
                    continue;
                RoomLog.Write("SHORT_PRELOAD_PAUSE reason=foreground url=" + entry.Work.Url);
                if (entry == startupShortPage && CanLoadStartupShort)
                    continue;
                ReleaseShortPreload(entry);
                entry.Attempted = false;
                entry.RetryAt = PlaybackState.Now + 1;
            }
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
            entry.FromHistory = false;
            entry.ArtworkRequested = false;
            entry.Pending = null;
        }

        private void RemoveShortPreload(ShortPreload entry)
        {
            shortPreloads.Remove(entry.Work.Url);
            shortPreloadOrder.Remove(entry.Work.Url);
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
            shortPreloadOrder.Remove(work.Url);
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
            if (!WebViewRuntime.Current.State.CanUseWebView)
                return;
            bool startup = CanPumpStartupShort;
            bool speculative = !CanBeginShortPreload && !startup;
            if (speculative ? !CanPrimeNextShort || loadingShortPreloads.Count != 0 : loadingShortPreloads.Count >= 2)
                return;
            double start = PlaybackState.Now;
            if (loadingShortPreloads.Any(candidate => start - candidate.StartedAt < ShortPreloadSlowAfter))
                return;
            var entry = startup ? startupShortPage : shortPreloadOrder.Select(url => shortPreloads[url])
                .FirstOrDefault(candidate => candidate.Loading == null && !candidate.Ready &&
                    !candidate.Attempted && start >= candidate.RetryAt);
            if (entry == null || startup && loadingShortPreloads.Count != 0)
                return;
            loadingShortPreloads.Add(entry);
            entry.Attempted = true;
            var lifetime = entry.Loading = new CancellationTokenSource();
            entry.StartedAt = start;
            entry.ExpiresAt = start + ShortPreloadTimeoutSeconds;
            lifetime.CancelAfter(TimeSpan.FromSeconds(ShortPreloadTimeoutSeconds));
            var deadline = Task.Delay(Timeout.Infinite, lifetime.Token);
            if (speculative)
                RoomLog.Write("SHORT_PRELOAD_PRIME url=" + entry.Work.Url);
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
                    opening = entry.Douyin.OpenAsync(work, preferModal: false, prioritizeFrame: true);
                }
                entry.Pending = opening;
                if (await Task.WhenAny(opening, deadline) != opening || lifetime.IsCancellationRequested)
                    return;
                await opening;
                double decodedAt = 0;
                while (HasShortPreloadView(entry) && !deadline.IsCompleted)
                {
                    if (entry == startupShortPage ? CanLoadStartupShort : CanBeginShortPreload || CanPrimeNextShort)
                    {
                        ulong stamp = entry.NavigationStamp;
                        var sampling = ReadShortPreloadFrame(entry);
                        entry.Pending = sampling;
                        if (await Task.WhenAny(sampling, deadline) != sampling || lifetime.IsCancellationRequested ||
                            !HasShortPreloadView(entry))
                            return;
                        var sample = await sampling;
                        if (sample != null && stamp != 0 && stamp == entry.NavigationStamp)
                        {
                            double now = PlaybackState.Now;
                            if (decodedAt == 0)
                                decodedAt = now;
                            double goal = Math.Min(ShortPreloadBufferGoal, Math.Max(0, sample.Duration - .15));
                            if (sample.BufferedSeconds >= goal || now - decodedAt >= 1.5)
                            {
                                entry.Stamp = stamp;
                                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                                    "SHORT_PRELOAD_READY url={0} frames={1} elapsedMs={2:F0} firstDecodedMs={3:F0} playableSeconds={4:F3}",
                                    entry.Work.Url, sample.Frames, (now - start) * 1000, (decodedAt - start) * 1000,
                                    sample.BufferedSeconds));
                                if (entry != startupShortPage)
                                    RequestShortPreviewArtwork(entry.Work);
                                return;
                            }
                        }
                        else
                            decodedAt = 0;
                        if (entry.Bilibili != null && entry.Bilibili.Error != null || entry.Douyin != null && entry.Douyin.Error != null)
                            return;
                    }
                    await Task.WhenAny(Task.Delay(inRoom ? 140 : 90), deadline);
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
                loadingShortPreloads.Remove(entry);
                PumpShortPreloads();
            }
        }

        private bool HasShortPreloadView(ShortPreload entry)
        {
            return entry.Bilibili != null || entry.Douyin != null;
        }

        private void MountShortPreload(FrameworkElement view)
        {
            PositionShortPreload(view);
            surface.Children.Add(view);
        }

        private static void PositionShortPreload(FrameworkElement view)
        {
            // Keep the native browser visible to its renderer. The parent HWND clips this child
            // outside the window, and the same WebView stays attached when the work is selected.
            view.Width = 1260;
            view.Height = 760;
            view.Margin = new Thickness(-10000, 0, 0, 0);
            view.HorizontalAlignment = HorizontalAlignment.Left;
            view.VerticalAlignment = VerticalAlignment.Top;
            view.IsEnabled = false;
        }

        private sealed class ShortPreloadSample
        {
            public readonly int Frames;
            public readonly double BufferedSeconds;
            public readonly double Duration;

            public ShortPreloadSample(int frames, double bufferedSeconds, double duration)
            {
                Frames = frames;
                BufferedSeconds = bufferedSeconds;
                Duration = duration;
            }
        }

        private async Task<ShortPreloadSample> ReadShortPreloadFrame(ShortPreload entry)
        {
            if (entry.Bilibili != null)
            {
                var sample = await entry.Bilibili.StepAsync(0, false, 0, false, muted: true, warm: true);
                return sample != null && sample.Ready && !sample.Mismatch && sample.Access == null &&
                    !sample.MissingPart && !sample.InvalidIdentity && sample.Cid > 0 && sample.Width > 0 && sample.Height > 0
                    ? new ShortPreloadSample(sample.Frames, sample.BufferedSeconds, sample.Duration) : null;
            }
            var douyinSample = await entry.Douyin.StepAsync(0, false, 0, muted: true, warm: true);
            return douyinSample != null && douyinSample.Ready && !douyinSample.Mismatch &&
                douyinSample.WorkId == entry.Work.DouyinId
                ? new ShortPreloadSample(douyinSample.Frames, douyinSample.BufferedSeconds, douyinSample.Duration) : null;
        }

        private void TrackShortOpening(ShortPreload prepared)
        {
            var work = IsShortVideo ? state.Viewing.Short.Work : null;
            openingShortUrl = work == null ? null : work.Url;
            shortOpeningPath = prepared == null ? ShortOpeningPath.Cold : prepared.FromSoloResume ? ShortOpeningPath.Resume :
                prepared.FromHistory ? ShortOpeningPath.History :
                prepared.Stamp != 0 ? ShortOpeningPath.Warm : ShortOpeningPath.InFlight;
            shortPlayableStamp = prepared == null ? 0 : prepared.Stamp;
            shortFallbackAt = (shortOpeningPath == ShortOpeningPath.History || shortOpeningPath == ShortOpeningPath.Resume) ? webOpening + 2.5 :
                shortOpeningPath == ShortOpeningPath.InFlight
                ? douyin == null ? Math.Min(prepared.ExpiresAt, webOpening + 8) : webOpening + 16
                : webOpening + 7;
            shortHandoffPending = prepared == null ? null : prepared.Pending;
            shortForegroundReadyNotified = shortForegroundPresented = false;
            shortForegroundInViewport = false;
            shortForegroundBufferHealthyAt = shortPresentedAt = 0;
            shortPlayWindowLogged = false;
            shortForegroundRevealed = prepared == null && shortBackdrop == null && douyin == null &&
                (!IsShortVideo || inRoom && !shortTransitionOwnsBackdrop);
            lastShortOpeningStage = null;
            shortFallbackProgress = 0;
            shortHandoffRoute = douyin == null ? null : douyin.Route;
            if (openingShortUrl != null)
            {
                if (openingShortSelection != state.Viewing.Short.Selection)
                {
                    openingShortSelection = state.Viewing.Short.Selection;
                    shortSelectionOpening = webOpening;
                }
                RoomLog.Write("SHORT_OPEN selection=" + openingShortSelection + " path=" +
                    shortOpeningPath.ToString().ToLowerInvariant() + " url=" + openingShortUrl);
            }
        }

        private bool ShouldRetryShortCold(bool failed)
        {
            return shortOpeningPath != ShortOpeningPath.Cold && !shortForegroundPresented &&
                (failed || PlaybackState.Now >= shortFallbackAt ||
                    CheckingRetainedShortStamp && !ShortHandoffPending &&
                    shortPlayableStamp != (web == null ? (ulong)douyin.NavigationStamp : web.NavigationStamp));
        }

        private bool ShortHandoffPending
        {
            get { return shortHandoffPending != null && !shortHandoffPending.IsCompleted; }
        }

        private void HoldShortBackdrop(FrameworkElement view, IDisposable browser)
        {
            ReleaseShortBackdrop();
            shortBackdropView = view;
            shortBackdrop = browser;
            view.IsEnabled = view.IsHitTestVisible = false;
        }

        private void ReleaseShortBackdrop()
        {
            if (shortBackdrop == null)
                return;
            surface.Children.Remove(shortBackdropView);
            shortBackdrop.Dispose();
            shortBackdrop = null;
            shortBackdropView = null;
        }

        private void ObserveShortHandoffRoute(string route)
        {
            if (shortOpeningPath != ShortOpeningPath.InFlight || shortForegroundPresented || route == shortHandoffRoute)
                return;
            shortHandoffRoute = route;
            ExtendDouyinHandoff(7);
        }

        private void ExtendDouyinHandoff(double graceSeconds)
        {
            var until = Math.Min(webOpening + 22, PlaybackState.Now + graceSeconds);
            if (until <= shortFallbackAt)
                return;
            shortFallbackAt = until;
            RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                "SHORT_HANDOFF_GRACE selection={0} route={1} stage={2} limitMs={3:F0} url={4}",
                openingShortSelection, shortHandoffRoute, lastShortOpeningStage, (until - webOpening) * 1000, openingShortUrl));
        }

        private void ObserveShortOpeningStage(string stage)
        {
            if (openingShortUrl == null || shortForegroundPresented || string.IsNullOrEmpty(stage) || stage == lastShortOpeningStage)
                return;
            lastShortOpeningStage = stage;
            if (stage == "video-element" || stage == "video-metadata" || stage == "buffering" || stage == "decoding")
                RequestShortOpeningPoster();
            if (shortOpeningPath == ShortOpeningPath.InFlight)
            {
                int progress = stage == "video-element" || stage == "video-metadata" ? 1 :
                    stage == "buffering" || stage == "decoding" || stage == "seeking" ? 2 : stage == "presenting" ? 3 : 0;
                if (progress > shortFallbackProgress)
                {
                    if (douyin != null)
                        ExtendDouyinHandoff(5);
                    else if (shortFallbackProgress == 0 && progress == 1)
                        shortFallbackAt = Math.Max(shortFallbackAt, PlaybackState.Now + 4);
                    shortFallbackProgress = progress;
                }
            }
            RoomLog.Write("SHORT_OPEN_STAGE selection=" + openingShortSelection + " stage=" + stage + " url=" + openingShortUrl);
        }

        private void ObserveShortForeground(FrameworkElement view, ulong stamp, int decoded, int presented,
            double position, double mediaDuration, double bufferedSeconds)
        {
            if (!IsShortVideo || openingShortUrl == null || decoded <= 0 ||
                CheckingRetainedShortStamp && stamp != shortPlayableStamp)
                return;
            double now = PlaybackState.Now;
            if (bufferedSeconds >= Math.Min(1.25, Math.Max(0, mediaDuration - position - .15)))
                shortForegroundBufferHealthyAt = now;
            if (stamp != 0)
                shortPlayableStamp = stamp;
            if (!shortForegroundRevealed)
            {
                view.ClearValue(FrameworkElement.WidthProperty);
                view.ClearValue(FrameworkElement.HeightProperty);
                view.ClearValue(FrameworkElement.MarginProperty);
                view.ClearValue(FrameworkElement.HorizontalAlignmentProperty);
                view.ClearValue(FrameworkElement.VerticalAlignmentProperty);
                shortForegroundRevealed = true;
                RoomLog.Write("SHORT_DECODED selection=" + openingShortSelection + " frames=" + decoded + " url=" + openingShortUrl);
                RenderShortPages();
                webSampleAfter = 0;
            }
            else if (!shortForegroundPresented && presented > 0 && CanMeasureShortPresentation && view.IsVisible)
            {
                shortForegroundPresented = true;
                shortPlayableStamp = stamp;
                ReleaseShortBackdrop();
                HideMessage();
                shortPresentedAt = now;
                shortPresentedPosition = position;
                long selection = state.Viewing.Short.Selection;
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "SHORT_FIRST_FRAME selection={0} path={1} decoded={2} presented={3} elapsedMs={4:F0} position={5:F3} playableSeconds={7:F3} url={6}",
                    selection, shortOpeningPath.ToString().ToLowerInvariant(), decoded, presented,
                    (now - shortSelectionOpening) * 1000, position, openingShortUrl, bufferedSeconds));
                var presentedFrame = ShortFramePresented;
                if (presentedFrame != null)
                    presentedFrame(selection, state.Viewing.Short.Work);
            }
            if (shortForegroundPresented && !shortPlayWindowLogged && now - shortPresentedAt >= 3)
            {
                shortPlayWindowLogged = true;
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "SHORT_PLAYBACK_WINDOW selection={0} wallSeconds={1:F3} positionDelta={2:F3} playableSeconds={3:F3} playing={4} url={5}",
                    state.Viewing.Short.Selection, now - shortPresentedAt, position - shortPresentedPosition,
                    bufferedSeconds, state.Playing, openingShortUrl));
            }
            NotifyShortForegroundReady();
        }

        private void NotifyShortForegroundReady()
        {
            // The controller refills lookahead when the foreground budget actually opens.
            if (shortForegroundReadyNotified || !shortForegroundPresented || !CanBeginShortPreload)
                return;
            shortForegroundReadyNotified = true;
            var ready = ShortForegroundReady;
            if (ready != null)
                ready();
        }
    }
}
