using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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

        public static byte[] Encode(BitmapSource bitmap)
        {
            for (var scale = 1.0; scale >= 0.25; scale *= 0.75)
            {
                BitmapSource picture = scale == 1 ? bitmap : new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
                foreach (int quality in new[] { 78, 60, 40, 22 })
                {
                    var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                    encoder.Frames.Add(BitmapFrame.Create(picture));
                    using (var stream = new MemoryStream())
                    {
                        encoder.Save(stream);
                        if (stream.Length <= ComparisonFrame.MaxBytes)
                            return stream.ToArray();
                    }
                }
            }
            return null;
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
