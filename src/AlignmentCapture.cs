using System;
using System.Globalization;
using System.Threading;

namespace TwinPlay
{
    internal sealed class AlignmentCapture
    {
        private readonly RoomPlayer player;
        private readonly SemaphoreSlim capture = new SemaphoreSlim(1);

        public AlignmentCapture(RoomPlayer player)
        {
            this.player = player;
        }

        public async void Run(HostSession session, AlignmentJob job)
        {
            var token = job.Token;
            var request = job.Request;
            try
            {
                await capture.WaitAsync(token);
                try
                {
                    if (!request.Source.SameAs(player.AlignmentIdentity))
                    {
                        session.SendAlignment(job, null, AlignmentStatus.Stale);
                        return;
                    }
                    var frame = await player.CaptureAlignmentReferenceAsync(request, token);
                    token.ThrowIfCancellationRequested();
                    if (session.SendAlignment(job, frame, frame == null ? AlignmentStatus.Unavailable : AlignmentStatus.Complete) && frame != null)
                        RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                            "HOST_ALIGNMENT_FRAME id={0:N} room={1:F3} local={2:F3}", request.Id, frame.RoomPosition, frame.LocalPosition));
                }
                finally { capture.Release(); }
            }
            catch (Exception error)
            {
                if (error is OperationCanceledException && token.IsCancellationRequested)
                    return;
                RoomLog.Write("HOST_ALIGNMENT_UNAVAILABLE id=" + request.Id.ToString("N") + " " +
                    error.GetType().Name + " " + error.Message);
                session.SendAlignment(job, null, AlignmentStatus.Unavailable);
            }
        }
    }
}
