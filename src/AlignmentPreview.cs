using System;
using System.Threading;
using System.Threading.Tasks;

namespace TwinPlay
{
    internal interface IAlignmentPreview : IDisposable
    {
        double Duration { get; }
        Task<AlignmentSample> ReadAsync(double position, TimeSpan timeout, CancellationToken cancellation);
    }

    internal sealed class AlignmentSample
    {
        public readonly double Position;
        public readonly byte[] Jpeg;

        public AlignmentSample(double position, byte[] jpeg)
        {
            Position = position;
            Jpeg = jpeg;
        }
    }

    internal sealed class AlignmentMedia
    {
        public readonly EpisodeSource Source;
        public readonly AlignmentSource Identity;
        public readonly double Duration;
        public readonly double Offset;

        public AlignmentMedia(EpisodeSource source, AlignmentSource identity, double duration)
        {
            Source = source;
            Identity = identity;
            Duration = duration;
            Offset = source.Offset;
        }

        public IAlignmentPreview Open(System.Windows.Window owner)
        {
            if (Source.IsWeb)
                return new BilibiliAlignmentPreview(owner, Source, Duration);
            return new VlcAlignmentPreview(Source, Duration);
        }
    }
}
