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

        public FrameworkElement View { get { return browser.View; } }
        public DouyinWork Work { get { return work; } }
        public string Error { get; private set; }
        public int SourceStamp { get { return !recovering && Error == null ? browser.SourceStamp : 0; } }

        public DouyinWorkView(string name, Action<string> mediaInput = null)
        {
            browser = new DouyinWebView(name, uri => work != null && (work.Matches(uri, false) || work.Matches(uri, true)),
                mediaInput: mediaInput);
        }

        public Task<bool> OpenAsync(DouyinWork requested, bool preferModal)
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
            deadline = PlaybackState.Now + (preferModal ? 12 : 16);
            return browser.NavigateAsync(modal ? work.ModalUrl : work.Url);
        }

        public async Task<T> ReadAsync<T>(object command) where T : DouyinWorkSample
        {
            if (work == null || recovering || Error != null)
                return null;
            var revision = generation;
            var sample = await browser.ReadAsync<T>(command);
            if (revision != generation || recovering)
                return null;
            var now = PlaybackState.Now;
            if (sample != null && sample.Ready && sample.WorkId == work.Id && !sample.Mismatch)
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
            settled = false;
            if (browser.Error == null && now < deadline)
                return null;
            if (attempts >= 2)
            {
                Error = browser.Error ?? "抖音未能载入指定作品，请重新打开。";
                return null;
            }

            // A full open of the same public work clears stale site state without following it to another work.
            attempts++;
            modal = !modal;
            RoomLog.Write("DOUYIN_WORK_RECOVERY id=" + work.Id + " attempt=" + attempts + " route=" +
                (modal ? "modal" : "detail") + " reason=" + (browser.Error ?? "load-timeout"));
            deadline = now + 12;
            recovering = true;
            try { await browser.NavigateAsync(modal ? work.ModalUrl : work.Url); }
            finally
            {
                if (revision == generation)
                    recovering = false;
            }
            return null;
        }

        public Task<WorkSocialState> SocialAsync(string action, double right, string workKey)
        {
            if (disposed || work == null || recovering || Error != null)
                return Task.FromResult<WorkSocialState>(null);
            return browser.ReadAsync<WorkSocialState>(new { action = "workSocial", id = work.Id, social = action, right, workKey },
                new { action });
        }

        public void SetMuted(bool muted) { browser.SetMuted(muted); }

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
    }
}
