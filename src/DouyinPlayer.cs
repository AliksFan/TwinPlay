using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;

namespace TwinPlay
{
    internal sealed class DouyinPlayer : IDisposable
    {
        private readonly DouyinWorkView browser;
        private bool sampling;
        private bool disposed;
        private int generation;

        public FrameworkElement View { get { return browser.View; } }
        public string Error { get { return browser.Error; } }
        public int NavigationStamp { get { return browser.SourceStamp; } }
        public event Action<string> MediaInput;

        public DouyinPlayer()
        {
            browser = new DouyinWorkView("抖音视频画面", action =>
            {
                var input = MediaInput;
                if (input != null)
                    input(action);
            });
            SetSocialInput(false);
        }

        public Task<bool> OpenAsync(DouyinWork requested)
        {
            if (requested == null)
                throw new ArgumentNullException("requested");
            if (disposed)
                return Task.FromResult(false);
            generation++;
            // The selected-work modal has the full collection chooser. Recovery still
            // accepts the same work on the official detail page when this route fails.
            return browser.OpenAsync(requested, true);
        }

        public void SetSocialInput(bool enabled)
        {
            View.Focusable = View.IsHitTestVisible = View.IsEnabled = enabled;
        }

        public Task<WorkSocialState> SocialAsync(string action, double right, string workKey)
        {
            return browser.SocialAsync(action, right, workKey);
        }

        public void ResumePreparedPlayback() { browser.ResumePreparedPlayback(); }

        public async Task<DouyinPlaybackSample> StepAsync(double position, bool play, long serial,
            double rate = 1, double volume = 1, bool muted = false, bool warm = false, bool measurePresentation = true)
        {
            if (disposed || browser.Work == null || sampling)
                return null;
            if (!PlaybackState.IsValidPosition(position) || !PlaybackState.IsValidRate(rate) ||
                double.IsNaN(volume) || volume < 0 || volume > 1)
                throw new ArgumentOutOfRangeException("position, rate or volume");

            sampling = true;
            var revision = generation;
            try
            {
                var sample = await browser.ReadAsync<DouyinPlaybackSample>(new
                {
                    action = "step", id = browser.Work.Id, position, play,
                    serial = serial.ToString(CultureInfo.InvariantCulture), rate, volume, muted, warm, measurePresentation
                });
                if (disposed || revision != generation)
                    return null;
                browser.SetMuted(muted || sample == null);
                return sample;
            }
            finally { sampling = false; }
        }

        public void Dispose()
        {
            disposed = true;
            browser.Dispose();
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
    }

    internal sealed class DouyinInteractions : IDisposable
    {
        private readonly DouyinWorkView browser = new DouyinWorkView("抖音作品互动");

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
