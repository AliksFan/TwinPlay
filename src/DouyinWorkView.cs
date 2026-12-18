using System;
using System.Threading.Tasks;
using System.Windows;

namespace TwinPlay
{
    internal sealed class DouyinWorkView : IDisposable
    {
        private readonly DouyinWebView browser;
        private DouyinWork work;
        private bool modal;
        private bool recovering;
        private bool disposed;
        private bool settled;
        private int attempts;
        private int generation;
        private double deadline;
        private double readySince;
        private bool prioritizeFrame;
        private bool waitedForMedia;
        private int missingPlayerStamp;
        private int playerFoundStamp;
        private int missingPlayerReads;
        private double missingPlayerSince;
        private double lastMissingPlayerRead;

        public FrameworkElement View { get { return browser.View; } }
        public DouyinWork Work { get { return work; } }
        public string Error { get; private set; }
        public string NavigationError { get { return Error ?? browser.Error; } }
        public int RecoveryAttempts { get { return attempts; } }
        public string Route { get { return modal ? "modal" : "detail"; } }
        public int SourceStamp { get { return !recovering && Error == null ? browser.SourceStamp : 0; } }

        public DouyinWorkView(string name, Action<string> mediaInput = null, Action<int> shortcut = null)
        {
            browser = new DouyinWebView(name, uri => work != null && (work.Matches(uri, false) || work.Matches(uri, true)),
                mediaInput: mediaInput);
            if (shortcut != null)
                browser.ShortcutInput += shortcut;
        }

        public Task<bool> OpenAsync(DouyinWork requested, bool preferModal, bool prioritizeFrame = false)
        {
            if (requested == null)
                throw new ArgumentNullException("requested");
            if (disposed)
                return Task.FromResult(false);
            work = requested;
            modal = preferModal;
            generation++;
            attempts = 0;
            recovering = false;
            settled = false;
            readySince = double.NaN;
            Error = null;
            this.prioritizeFrame = prioritizeFrame;
            waitedForMedia = false;
            missingPlayerReads = 0;
            playerFoundStamp = 0;
            deadline = PlaybackState.Now + (preferModal ? 12 : 16);
            return browser.NavigateAsync(modal ? work.ModalUrl : work.Url);
        }

        public async Task<T> ReadAsync<T>(object command) where T : DouyinWorkSample
        {
            if (work == null || recovering || Error != null)
                return null;
            var revision = generation;
            var sample = await ReadPageAsync<T>(command);
            if (revision != generation || recovering)
                return null;
            var now = PlaybackState.Now;
            var playback = sample as DouyinPlaybackSample;
            if (sample != null && sample.Ready && sample.WorkId == work.Id && !sample.Mismatch &&
                (!prioritizeFrame || playback == null || playback.Frames > 0))
            {
                if (browser.Address != null)
                    modal = work.Matches(browser.Address, true);
                settled = true;
                if (double.IsNaN(readySince))
                    readySince = now;
                if (now - readySince >= 2)
                    attempts = 0;
                deadline = now + 6;
                return sample;
            }

            browser.SetMuted(true);
            readySince = double.NaN;
            if (settled && browser.IsLoading)
                deadline = now + 12;
            else if (settled && prioritizeFrame && sample != null &&
                (sample.OpeningStage == "seeking" || sample.OpeningStage == "buffering"))
                deadline = now + 14;
            settled = false;
            if (prioritizeFrame && !waitedForMedia && sample != null &&
                (sample.OpeningStage == "video-element" || sample.OpeningStage == "video-metadata"))
            {
                deadline = Math.Max(deadline, now + 6);
                waitedForMedia = true;
            }
            if (browser.Error == null && now < deadline)
                return sample != null && !sample.Mismatch ? sample : null;
            if (attempts >= 2)
            {
                Error = browser.Error ?? "抖音未能载入指定作品，请重新打开。";
                return null;
            }

            // A full open of the same public work clears stale site state without following it to another work.
            attempts++;
            modal = !modal;
            RoomLog.Write("DOUYIN_WORK_RECOVERY id=" + work.Id + " attempt=" + attempts + " route=" +
                Route + " reason=" + (browser.Error ?? (sample == null ? null : sample.OpeningStage) ?? "load-timeout"));
            deadline = now + 12;
            waitedForMedia = false;
            recovering = true;
            try { await browser.NavigateAsync(modal ? work.ModalUrl : work.Url); }
            finally
            {
                if (revision == generation)
                    recovering = false;
            }
            return null;
        }

        public async Task<T> ReadPageAsync<T>(object command) where T : DouyinWorkSample
        {
            if (disposed || work == null || recovering || Error != null)
                return null;
            int revision = generation, stamp = SourceStamp;
            var sample = await browser.ReadAsync<T>(command);
            if (disposed || revision != generation || recovering || stamp == 0 || stamp != SourceStamp)
                return null;
            if (browser.Address != null)
                modal = work.Matches(browser.Address, true);
            if (sample is DouyinPlaybackSample)
            {
                double now = PlaybackState.Now;
                if (!sample.Mismatch && sample.WorkId == work.Id && sample.OpeningStage == "work-container")
                {
                    if (missingPlayerReads == 0 || stamp != missingPlayerStamp || now - lastMissingPlayerRead > .8)
                    {
                        missingPlayerSince = now;
                        missingPlayerReads = 0;
                    }
                    missingPlayerStamp = stamp;
                    lastMissingPlayerRead = now;
                    missingPlayerReads++;
                }
                else
                {
                    missingPlayerReads = 0;
                    if (!sample.Mismatch && sample.WorkId == work.Id)
                        playerFoundStamp = stamp;
                }
            }
            else if (sample == null)
                missingPlayerReads = 0;
            return sample;
        }

        public double MissingPlayerSeconds
        {
            get
            {
                double now = PlaybackState.Now;
                return missingPlayerReads >= 3 && missingPlayerStamp == SourceStamp &&
                    missingPlayerStamp != playerFoundStamp &&
                    now - lastMissingPlayerRead <= .8 ? lastMissingPlayerRead - missingPlayerSince : 0;
            }
        }

        public void CompleteOpening(int usedRecoveries)
        {
            ResumePreparedPlayback();
            attempts = usedRecoveries;
            settled = true;
        }

        public Task<WorkSocialState> SocialAsync(string action, double right, double width, string workKey, WorkSocialContext context)
        {
            if (disposed || work == null || recovering || Error != null)
                return Task.FromResult<WorkSocialState>(null);
            return browser.ReadAsync<WorkSocialState>(new { action = "workSocial", id = work.Id, social = action, right, width, workKey, context },
                new { action, context });
        }

        public async Task<ShortArtworkCapture> ReadShortArtwork(ShortWork requested, bool posterOnly)
        {
            var current = work;
            int stamp = SourceStamp;
            if (disposed || stamp == 0 || current == null || current.Id != requested.DouyinId)
                return null;
            var artwork = await browser.ReadAsync<ShortArtworkCapture>(new { action = "shortArtwork", id = current.Id,
                posterOnly, maxDimension = ShortArtworkCapture.MaxDimension, maxBase64 = ShortArtworkCapture.MaxBase64 });
            return !disposed && current == work && stamp == SourceStamp ? artwork : null;
        }

        public void SetMuted(bool muted) { browser.SetMuted(muted); }

        public async Task HoldFrame(bool rewind, bool park)
        {
            var current = work;
            browser.SetMuted(true);
            if (current != null)
                await browser.ReadAsync<DouyinPlaybackSample>(new { action = "holdFrame", id = current.Id, replayHistory = rewind, park });
        }

        public void ResumePreparedPlayback()
        {
            // A prepared page may sit paused for longer than the normal read deadline.
            // Allow the first room-clock seek to settle on that same page.
            readySince = double.NaN;
            deadline = PlaybackState.Now + 12;
        }

        public void Dispose()
        {
            disposed = true;
            generation++;
            work = null;
            browser.Dispose();
        }
    }

    internal abstract class DouyinWorkSample
    {
        public string WorkId { get; set; }
        public bool Mismatch { get; set; }
        public bool Ready { get; set; }
        public string OpeningStage { get; set; }
    }
}
