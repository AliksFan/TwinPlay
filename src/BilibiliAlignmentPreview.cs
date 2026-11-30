using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TwinPlay
{
    internal sealed class BilibiliAlignmentPreview : IAlignmentPreview
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(60);
        private readonly Panel mount;
        private readonly Canvas surface;
        private readonly BilibiliBrowser browser;
        private readonly Task opening;
        private bool disposed;
        private long serial;

        public double Duration { get; private set; }

        public BilibiliAlignmentPreview(Window owner, EpisodeSource source, double duration)
        {
            mount = owner.Content as Panel;
            if (mount == null || source == null || !source.IsWeb)
                throw new InvalidOperationException("无法打开 B 站的后台画面预览。");

            Duration = duration;
            browser = new BilibiliBrowser(alignmentOnly: true);
            // Canvas leaves the room layout's measured size unchanged. The decoder still has a fixed render size.
            surface = new Canvas { Opacity = 0, IsHitTestVisible = false };
            browser.View.Width = 640;
            browser.View.Height = 360;
            surface.Children.Add(browser.View);
            Panel.SetZIndex(surface, -1);
            mount.Children.Add(surface);
            opening = browser.OpenAsync(source);
        }

        public async Task<AlignmentSample> ReadAsync(double position, TimeSpan timeout, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (disposed || double.IsNaN(position) || double.IsInfinity(position) || position < 0 ||
                (Duration > 0 && position >= Duration))
                return null;

            var elapsed = Stopwatch.StartNew();
            long request = ++serial;
            while (!disposed && request == serial && elapsed.Elapsed < timeout)
            {
                var failure = browser.Error;
                if (failure != null)
                {
                    if (browser.NavigationFailed)
                        return null;
                    throw new InvalidOperationException(failure);
                }

                var read = opening.IsCompleted ? browser.ReadAlignmentAsync(position, request) : null;
                if (read != null && !read.IsCompleted)
                {
                    var remaining = timeout - elapsed.Elapsed;
                    if (remaining <= TimeSpan.Zero ||
                        await Task.WhenAny(read, Task.Delay(remaining, cancellation)) != read)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        return null;
                    }
                }
                var frame = read == null ? null : await read;
                cancellation.ThrowIfCancellationRequested();
                if (disposed || request != serial)
                    return null;
                if (frame != null)
                {
                    if (!double.IsNaN(frame.Duration) && !double.IsInfinity(frame.Duration) && frame.Duration > 0)
                        Duration = frame.Duration;
                    switch (frame.Status)
                    {
                        case "protected": throw new InvalidOperationException("B 站保护内容无法用于对齐画面。");
                        case "unsupported": throw new InvalidOperationException("当前 B 站来源无法用于对齐画面。");
                        case "access": throw new InvalidOperationException("B 站当前未提供正片播放，无法用于对齐画面。");
                        case "source": throw new InvalidOperationException("B 站后台预览的分集与当前片源不一致。");
                        case "boundary": return null;
                    }
                    if (!string.IsNullOrEmpty(frame.Jpeg) && !double.IsNaN(frame.Position) &&
                        Math.Abs(frame.Position - position) <= 0.015)
                    {
                        byte[] jpeg;
                        try { jpeg = Convert.FromBase64String(frame.Jpeg); }
                        catch (FormatException) { return null; }
                        if (jpeg.Length >= 4 && jpeg.Length <= ComparisonFrame.MaxBytes)
                            return new AlignmentSample(frame.Position, jpeg);
                    }
                }
                var interval = timeout - elapsed.Elapsed;
                if (interval > TimeSpan.Zero)
                    await Task.Delay(interval < PollInterval ? interval : PollInterval, cancellation);
            }
            return null;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            mount.Children.Remove(surface);
            browser.Dispose();
        }
    }
}
