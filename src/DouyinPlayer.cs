using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;

namespace TwinPlay
{
    internal sealed class DouyinPlayer : IDisposable
    {
        private const double MissingPlayerDelay = 4;
        private const double PresentationGrace = 1.25;
        private const int RecoveryLimit = 2;

        private sealed class Page
        {
            public DouyinWorkView Browser;
            public Task<DouyinPlaybackSample> Pending;
            public long Serial;
            public int Stamp;
            public string Stage;

            public void Navigate(DouyinWork work, bool modal)
            {
                // The opening sampler observes the browser's navigation state.
                Browser.OpenAsync(work, modal, prioritizeFrame: true);
            }
        }

        private static int nextNavigationStamp;
        private Page active;
        private Page other;
        private Page stampedPage;
        private int sourceStamp;
        private int navigationStamp;
        private bool sampling;
        private bool disposed;
        private bool held;
        private int generation;
        private bool opening;
        private bool raced;
        private bool candidateChosen;
        private bool switchedAfterReveal;
        private bool allowInput;
        private string openingError;
        private double openingAt;
        private double deadline;
        private double recoveryAt;
        private double presentationSince;
        private long openingSelection;
        private int recoveries;
        private Action<FrameworkElement> mountAlternate;
        private Action<FrameworkElement> changeCandidate;

        public FrameworkElement View { get { return active.Browser.View; } }
        public string Error { get { return opening ? openingError : active.Browser.Error; } }
        public int NavigationStamp
        {
            get
            {
                int stamp = active.Browser.SourceStamp;
                if (stamp == 0)
                    return 0;
                if (stampedPage != active || sourceStamp != stamp)
                {
                    stampedPage = active;
                    sourceStamp = stamp;
                    navigationStamp = ++nextNavigationStamp;
                }
                return navigationStamp;
            }
        }
        public string Route { get { return active.Browser.Route; } }
        public event Action<string> MediaInput;
        public event Action<int> ShortcutInput;

        public DouyinPlayer()
        {
            active = CreatePage();
        }

        private Page CreatePage()
        {
            var page = new Page();
            page.Browser = new DouyinWorkView("抖音视频画面", action =>
            {
                if (allowInput && page == active && MediaInput != null)
                    MediaInput(action);
            }, key =>
            {
                if (allowInput && page == active && ShortcutInput != null)
                    ShortcutInput(key);
            });
            var view = page.Browser.View;
            view.Focusable = view.IsHitTestVisible = view.IsEnabled = false;
            return page;
        }

        public Task<bool> OpenAsync(DouyinWork requested, bool preferModal = true, bool prioritizeFrame = false)
        {
            if (requested == null)
                throw new ArgumentNullException("requested");
            if (disposed)
                return Task.FromResult(false);
            generation++;
            held = false;
            allowInput = false;
            active.Browser.SetMuted(true);
            return active.Browser.OpenAsync(requested, preferModal, prioritizeFrame);
        }

        public void BeginForeground(long selection, double start, double timeout,
            Action<FrameworkElement> mount, Action<FrameworkElement> change)
        {
            generation++;
            held = false;
            opening = true;
            allowInput = false;
            openingSelection = selection;
            openingAt = start;
            deadline = start + timeout;
            recoveryAt = start + (Route == "detail" ? 16 : 12);
            presentationSince = double.NaN;
            recoveries = active.Browser.RecoveryAttempts;
            raced = candidateChosen = switchedAfterReveal = false;
            openingError = null;
            mountAlternate = mount;
            changeCandidate = change;
            active.Browser.SetMuted(true);
        }

        public void ConfirmForeground(int stamp)
        {
            if (!opening || openingError != null || stamp == 0 || stamp != NavigationStamp)
                return;
            LogOpening("PRESENTED", Route, "foreground-frame");
            opening = false;
            allowInput = true;
            active.Pending = null;
            active.Browser.CompleteOpening(recoveries);
            ReleaseOther();
            ClearForegroundCallbacks();
        }

        public void SetSocialInput(bool enabled)
        {
            View.Focusable = View.IsHitTestVisible = View.IsEnabled = enabled && allowInput;
        }

        public Task<WorkSocialState> SocialAsync(string action, double right, double width, string workKey, WorkSocialContext context)
        {
            return allowInput ? active.Browser.SocialAsync(action, right, width, workKey, context) :
                Task.FromResult<WorkSocialState>(null);
        }

        public void ResumePreparedPlayback()
        {
            held = false;
            active.Browser.ResumePreparedPlayback();
        }

        public Task<ShortArtworkCapture> ReadShortArtwork(ShortWork work, bool posterOnly)
        {
            return active.Browser.ReadShortArtwork(work, posterOnly);
        }

        public Task HoldFrame(bool rewind = false, bool park = false)
        {
            generation++;
            held = true;
            opening = false;
            allowInput = false;
            SetSocialInput(false);
            active.Pending = null;
            var hold = active.Browser.HoldFrame(rewind, park);
            ReleaseOther();
            ClearForegroundCallbacks();
            return hold;
        }

        public async Task<DouyinPlaybackSample> StepAsync(double position, bool play, long serial,
            double rate = 1, double volume = 1, bool muted = false, bool warm = false, bool measurePresentation = true,
            bool firstShortFrame = false, bool replayHistory = false)
        {
            if (disposed || held && warm || active.Browser.Work == null || sampling)
                return null;
            if (!PlaybackState.IsValidPosition(position) || !PlaybackState.IsValidRate(rate) ||
                double.IsNaN(volume) || volume < 0 || volume > 1)
                throw new ArgumentOutOfRangeException("position, rate or volume");

            if (held)
                ResumePreparedPlayback();
            if (opening && !warm)
                return await StepOpeningAsync(position, play, serial, rate, volume, measurePresentation, replayHistory);

            sampling = true;
            var revision = generation;
            var page = active;
            try
            {
                var sample = await page.Browser.ReadAsync<DouyinPlaybackSample>(new
                {
                    action = "step", id = page.Browser.Work.Id, position, play,
                    serial = serial.ToString(CultureInfo.InvariantCulture), rate, volume,
                    muted = muted || warm, warm, measurePresentation, firstShortFrame, replayHistory
                });
                if (disposed || revision != generation)
                    return null;
                page.Browser.SetMuted(muted || warm || sample == null || !sample.Ready ||
                    sample.Mismatch || sample.WorkId != page.Browser.Work.Id || sample.Frames <= 0);
                return sample;
            }
            finally { sampling = false; }
        }

        private async Task<DouyinPlaybackSample> StepOpeningAsync(double position, bool play, long serial, double rate,
            double volume, bool measurePresentation, bool replayHistory)
        {
            CheckForegroundDeadline();
            if (openingError != null)
                return null;
            int revision = generation;
            var first = active;
            var second = other;
            QueueOpeningRead(first, position, play, serial, rate, volume, measurePresentation, replayHistory);
            if (second != null)
                QueueOpeningRead(second, position, play, serial, rate, volume, false, replayHistory);

            // Resume on the first page reply. A slow script must not block the other page or the open deadline.
            var shortWait = Task.Delay(75);
            if (second == null)
                await Task.WhenAny(first.Pending, shortWait);
            else
                await Task.WhenAny(first.Pending, second.Pending, shortWait);

            if (disposed || revision != generation || !opening || openingError != null || first != active || second != other)
                return null;
            double now = PlaybackState.Now;
            var primary = ReadOpening(first, serial);
            var alternate = second == null ? null : ReadOpening(second, serial);
            bool primaryReady = IsAtTarget(primary, position, play);
            bool otherReady = IsAtTarget(alternate, position, play);

            if (measurePresentation && double.IsNaN(presentationSince))
                presentationSince = now;
            else if (!measurePresentation)
                presentationSince = double.NaN;

            bool primaryPresented = primaryReady && primary.Presented > 0 && measurePresentation &&
                IsAtTarget(primary, position, play, presented: true);
            bool presentationStalled = !double.IsNaN(presentationSince) &&
                now - presentationSince >= PresentationGrace;
            if (otherReady && !switchedAfterReveal && !primaryPresented &&
                ((!primaryReady && !candidateChosen) || active.Browser.NavigationError != null || presentationStalled))
            {
                switchedAfterReveal = measurePresentation;
                string reason = presentationStalled ? "presentation-stalled" :
                    active.Browser.NavigationError != null ? "active-navigation-error" : "decoded-first";
                var previous = active;
                active = other;
                other = previous;
                candidateChosen = true;
                presentationSince = double.NaN;
                changeCandidate(previous.Browser.View);
                LogOpening("CANDIDATE", Route, reason);
                return alternate;
            }
            candidateChosen |= primaryReady;
            if (primaryReady && primary.Presented > 0 && !primaryPresented)
                primary.Presented = 0;

            bool routesUnavailable = active.Browser.NavigationError != null &&
                (other == null || other.Browser.NavigationError != null);
            if (!raced && recoveries < RecoveryLimit && Route == "detail" &&
                active.Browser.MissingPlayerSeconds >= MissingPlayerDelay)
            {
                raced = true;
                recoveries++;
                other = CreatePage();
                mountAlternate(other.Browser.View);
                LogOpening("PARALLEL", "modal", "work-container");
                other.Navigate(active.Browser.Work, modal: true);
            }
            else if (!primaryReady && recoveries < RecoveryLimit &&
                (routesUnavailable || !raced && now >= recoveryAt &&
                    (active.Stage == null || active.Stage == "wrong-work" || active.Stage == "work-container")))
            {
                recoveries++;
                active.Pending = null;
                active.Stage = null;
                candidateChosen = false;
                bool modal = raced ? Route == "modal" : Route == "detail";
                LogOpening("RECOVERY", modal ? "modal" : "detail", routesUnavailable ? "navigation-error" : "route-timeout");
                ReleaseOther();
                changeCandidate(View);
                active.Navigate(active.Browser.Work, modal);
                recoveryAt = now + 12;
                return null;
            }
            else if (routesUnavailable && recoveries >= RecoveryLimit)
            {
                FailOpening("navigation-error", active.Browser.NavigationError);
                return null;
            }
            return primary;
        }

        public void CheckForegroundDeadline()
        {
            if (opening && openingError == null && PlaybackState.Now >= deadline)
                FailOpening("opening-deadline", "抖音迟迟没有呈现画面。");
        }

        private static void QueueOpeningRead(Page page, double position, bool play, long serial,
            double rate, double volume, bool measurePresentation, bool replayHistory)
        {
            if (page.Pending != null)
                return;
            var browser = page.Browser;
            page.Serial = serial;
            page.Stamp = browser.SourceStamp;
            page.Pending = browser.ReadPageAsync<DouyinPlaybackSample>(new
            {
                action = "step", id = browser.Work.Id, position, play,
                serial = serial.ToString(CultureInfo.InvariantCulture), rate, volume, muted = true, warm = false,
                measurePresentation, firstShortFrame = true, replayHistory, alignOpening = true
            });
        }

        private static DouyinPlaybackSample ReadOpening(Page page, long serial)
        {
            if (!page.Pending.IsCompleted)
                return null;
            var browser = page.Browser;
            var pending = page.Pending;
            page.Pending = null;
            var sample = pending.GetAwaiter().GetResult();
            if (sample == null || page.Serial != serial || page.Stamp == 0 || page.Stamp != browser.SourceStamp)
                return null;
            if (sample.OpeningStage != null)
                page.Stage = sample.OpeningStage;
            return !sample.Mismatch && sample.WorkId == browser.Work.Id ? sample : null;
        }

        public static bool IsAtTarget(DouyinPlaybackSample sample, double requested, bool play, bool presented = false)
        {
            if (sample == null || sample.Mismatch || !sample.Ready || sample.Seeking || sample.Frames <= 0 ||
                sample.Width <= 0 || sample.Height <= 0 || sample.Duration <= 0)
                return false;
            double target = Math.Min(requested, sample.Duration - Math.Min(.12, sample.Duration / 8));
            return Math.Abs((presented ? sample.PresentedPosition : sample.Position) - target) <= (play ? .95 : .12);
        }

        private async void FailOpening(string reason, string error)
        {
            openingError = error;
            active.Pending = null;
            var hold = active.Browser.HoldFrame(false, park: true);
            LogOpening("FAILED", Route, reason);
            ReleaseOther();
            ClearForegroundCallbacks();
            await hold;
        }

        private void LogOpening(string action, string route, string reason)
        {
            RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                "SHORT_DOUYIN_{0} selection={1} id={2} route={3} reason={4} recoveries={5} elapsedMs={6:F0}",
                action, openingSelection, active.Browser.Work.Id, route, reason, recoveries,
                (PlaybackState.Now - openingAt) * 1000));
        }

        private void ReleaseOther()
        {
            if (other == null)
                return;
            other.Browser.SetMuted(true);
            var view = other.Browser.View;
            var parent = view.Parent as System.Windows.Controls.Panel;
            if (parent != null)
                parent.Children.Remove(view);
            other.Browser.Dispose();
            other = null;
        }

        private void ClearForegroundCallbacks()
        {
            mountAlternate = null;
            changeCandidate = null;
        }

        public void Dispose()
        {
            disposed = true;
            generation++;
            allowInput = false;
            active.Browser.SetMuted(true);
            ReleaseOther();
            active.Browser.Dispose();
            ClearForegroundCallbacks();
        }
    }

    internal sealed class DouyinPlaybackSample : DouyinWorkSample
    {
        public bool Seeking { get; set; }
        public double Duration { get; set; }
        public double Position { get; set; }
        public bool Paused { get; set; }
        public bool Ended { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double Rate { get; set; }
        public int Frames { get; set; }
        public int Presented { get; set; }
        public double PresentedPosition { get; set; }
        public double BufferedSeconds { get; set; }
    }

    internal sealed class DouyinInteractions : IDisposable
    {
        private readonly DouyinWorkView browser;

        public DouyinInteractions(Action<int> shortcut)
        {
            browser = new DouyinWorkView("抖音作品互动", shortcut: shortcut);
        }

        public FrameworkElement View { get { return browser.View; } }
        public string Error { get { return browser.Error; } }
        public string CopyUrl { get { return browser.Work == null ? null : browser.Work.Url; } }

        public Task<bool> OpenAsync(DouyinWork requested)
        {
            return browser.OpenAsync(requested, true);
        }

        public Task<DouyinInteractionSample> ReadAsync()
        {
            return browser.Work == null ? Task.FromResult<DouyinInteractionSample>(null) :
                browser.ReadAsync<DouyinInteractionSample>(new { action = "interactions", id = browser.Work.Id });
        }

        public async Task<bool> LocateAsync(string target)
        {
            if (browser.Work == null)
                return false;
            var sample = await browser.ReadAsync<DouyinInteractionSample>(
                new { action = "locateInteraction", id = browser.Work.Id, target });
            return sample != null && sample.Located;
        }

        public async Task<bool> ShowCommentsAsync()
        {
            if (browser.Work == null)
                return false;
            var sample = await browser.ReadAsync<DouyinInteractionSample>(new { action = "showComments", id = browser.Work.Id });
            return sample != null && sample.Comments;
        }

        public void Dispose()
        {
            browser.Dispose();
        }
    }

    internal sealed class DouyinInteractionSample : DouyinWorkSample
    {
        public bool Located { get; set; }
        public bool Comments { get; set; }
        public int VisibleComments { get; set; }
        public bool Danmaku { get; set; }
        public int VisibleDanmaku { get; set; }
        public bool Like { get; set; }
        public bool Favorite { get; set; }
        public bool Follow { get; set; }
        public bool Share { get; set; }
        public bool? Liked { get; set; }
        public bool? Favorited { get; set; }
    }
}
