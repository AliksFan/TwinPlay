using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace TwinPlay
{
    internal sealed class AlignmentCapture
    {
        private readonly Window owner;
        private readonly RoomPlayer player;
        private readonly SemaphoreSlim decoders = new SemaphoreSlim(2);

        public AlignmentCapture(Window owner, RoomPlayer player)
        {
            this.owner = owner;
            this.player = player;
        }

        public async void Run(HostSession session, AlignmentJob job)
        {
            var token = job.Token;
            var request = job.Request;
            try
            {
                await decoders.WaitAsync(token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    var media = player.GetAlignmentMedia();
                    if (media == null || !media.Identity.SameAs(request.Source))
                    {
                        Reply(session, job, new ComparisonFrame[0], AlignmentStatus.Stale);
                        return;
                    }

                    using (var preview = media.Open(owner))
                    {
                        await ReadBatch(session, job, media, preview);
                    }
                }
                finally { decoders.Release(); }
            }
            catch (Exception error)
            {
                if (error is OperationCanceledException && token.IsCancellationRequested)
                    return;
                RoomLog.Write("HOST_ALIGNMENT_UNAVAILABLE id=" + request.Id.ToString("N") + " " +
                    error.GetType().Name + " " + error.Message);
                Reply(session, job, new ComparisonFrame[0], AlignmentStatus.Unavailable);
            }
        }

        private static async Task ReadBatch(HostSession session, AlignmentJob job, AlignmentMedia media,
            IAlignmentPreview preview)
        {
            var request = job.Request;
            var first = true;
            var batch = new List<ComparisonFrame>();
            var missing = new List<int>();
            for (int index = 0; index < AlignmentRequest.Count; index++)
            {
                double target = request.PositionAt(index) + media.Offset;
                if (!HasTarget(request.PositionAt(index), target, preview.Duration))
                    continue;
                var budget = media.Source.IsWeb
                    ? (first ? 4.5 : 0.65)
                    : (first ? 1.4 : 0.40);
                var frame = await ReadFrame(job, preview, index, target, budget);
                first = false;
                if (frame != null)
                    batch.Add(frame);
                else
                    missing.Add(index);
            }
            if (missing.Count == 0)
            {
                Reply(session, job, batch, AlignmentStatus.Complete);
                return;
            }
            if (!Reply(session, job, batch, AlignmentStatus.Partial))
                return;
            foreach (int index in missing)
            {
                double target = request.PositionAt(index) + media.Offset;
                if (!HasTarget(request.PositionAt(index), target, preview.Duration))
                    continue;
                var frame = await ReadFrame(job, preview, index, target, media.Source.IsWeb ? 2.2 : 1.1);
                if (frame != null && !Reply(session, job, new[] { frame }, AlignmentStatus.Partial))
                    return;
            }
            Reply(session, job, new ComparisonFrame[0], AlignmentStatus.Complete);
        }

        private static bool HasTarget(double room, double local, double duration)
        {
            return PlaybackState.IsValidPosition(room) && PlaybackState.IsValidPosition(local) &&
                (duration == 0 || local < duration);
        }

        private static async Task<ComparisonFrame> ReadFrame(AlignmentJob job, IAlignmentPreview preview,
            int index, double target, double seconds)
        {
            job.Token.ThrowIfCancellationRequested();
            var sample = await preview.ReadAsync(target, TimeSpan.FromSeconds(seconds), job.Token);
            job.Token.ThrowIfCancellationRequested();
            return IsUsable(sample, target)
                ? new ComparisonFrame(job.Request.Id, index, sample.Position, sample.Jpeg) : null;
        }

        internal static bool IsUsable(AlignmentSample sample, double target)
        {
            return sample != null && PlaybackState.IsValidPosition(sample.Position) &&
                Math.Abs(sample.Position - target) <= 0.18 && sample.Jpeg != null &&
                sample.Jpeg.Length >= 4 && sample.Jpeg.Length <= ComparisonFrame.MaxBytes;
        }

        private static bool Reply(HostSession session, AlignmentJob job, IList<ComparisonFrame> frames,
            AlignmentStatus status)
        {
            if (!session.SendAlignment(job, frames, status))
                return false;
            foreach (var frame in frames)
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "HOST_ALIGNMENT_FRAME id={0:N} index={1} room={2:F3} local={3:F3}",
                    job.Request.Id, frame.Index, job.Request.PositionAt(frame.Index), frame.LocalPosition));
            RoomLog.Write("HOST_ALIGNMENT_BATCH id=" + job.Request.Id.ToString("N") +
                " frames=" + frames.Count + " status=" + status);
            return true;
        }
    }
}
