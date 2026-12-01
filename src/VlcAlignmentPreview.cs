using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace TwinPlay
{
    internal sealed class VlcAlignmentPreview : IAlignmentPreview
    {
        private readonly string path;
        private readonly bool canRetryWithAvformat;
        private readonly object decoderGate = new object();
        private readonly CancellationTokenSource closed = new CancellationTokenSource();
        private LibVLC engine;
        private TimestampedFilePreview timestamped;
        private bool timestampedUnavailable;
        private uint videoWidth;
        private uint videoHeight;
        private double duration;
        private bool disposed;

        public VlcAlignmentPreview(EpisodeSource source, double duration)
        {
            if (source == null || source.IsWeb || !source.IsAvailable)
                throw new InvalidOperationException("找不到当前集的本地视频，无法预览。");
            path = source.FilePath;
            canRetryWithAvformat = VlcRuntime.IsMp4Family(path);
            this.duration = duration;
        }

        public double Duration { get { return Volatile.Read(ref duration); } }

        public async Task<AlignmentSample> ReadAsync(double position, TimeSpan timeout, CancellationToken cancellation)
        {
            CancellationTokenSource request;
            lock (closed)
            {
                if (disposed)
                    throw new OperationCanceledException();
                request = CancellationTokenSource.CreateLinkedTokenSource(cancellation, closed.Token);
            }
            using (request)
            {
                var token = request.Token;
                return await Task.Run(() =>
                {
                    lock (decoderGate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (double.IsNaN(position) || double.IsInfinity(position) || position < 0 ||
                            (Duration > 0 && position >= Duration) || timeout <= TimeSpan.Zero)
                            return null;
                        return Decode(position, timeout, token);
                    }
                }, token).ConfigureAwait(false);
            }
        }

        private AlignmentSample Decode(double position, TimeSpan timeout, CancellationToken token)
        {
            if (!timestampedUnavailable)
            {
                try
                {
                    timestamped = timestamped ?? new TimestampedFilePreview(path);
                    return timestamped.Read(position, timeout, token);
                }
                catch (Exception error)
                {
                    if (!(error is COMException || error is NotSupportedException || error is DllNotFoundException ||
                        error is EntryPointNotFoundException))
                        throw;
                    timestampedUnavailable = true;
                    if (timestamped != null)
                    {
                        timestamped.Dispose();
                        timestamped = null;
                    }
                    RoomLog.Write("GUEST_ALIGNMENT_VLC_CLOCK " + error.GetType().Name + " " + error.HResult.ToString("X8"));
                }
            }
            if (engine == null)
            {
                try { engine = VlcRuntime.Open(); }
                catch (Exception error)
                {
                    throw new InvalidOperationException("无法启动 VLC 预览解码器。", error);
                }
            }
            if (videoWidth == 0)
                ReadFormat(token);
            if (Duration > 0 && position >= Duration)
                return null;

            var budget = Stopwatch.StartNew();
            var retryBudget = TimeSpan.FromMilliseconds(380);
            bool retry = canRetryWithAvformat && position > 0.25 && timeout >= retryBudget + retryBudget;
            var sample = DecodeAt(position, retry ? timeout - retryBudget : timeout, token, false);
            if (sample != null || !retry || budget.Elapsed >= timeout)
                return sample;
            token.ThrowIfCancellationRequested();
            return DecodeAt(position, timeout - budget.Elapsed, token, true);
        }

        private AlignmentSample DecodeAt(double position, TimeSpan timeout, CancellationToken token, bool useAvformat)
        {
            // Open a fresh input for each timestamp so no callbacks can deliver a previous seek's frame.
            using (var ready = new ManualResetEventSlim())
            using (var buffers = new FrameBuffers(videoWidth, videoHeight))
            using (var player = new MediaPlayer(engine))
            using (var media = new Media(engine, path, FromType.FromPath))
            {
                media.AddOption(":start-time=" + position.ToString("F6", CultureInfo.InvariantCulture));
                media.AddOption(":no-audio");
                media.AddOption(":no-spu");
                media.AddOption(":avcodec-hw=none");
                media.AddOption(":file-caching=100");
                media.AddOption(":no-drop-late-frames");
                media.AddOption(":no-skip-frames");
                if (useAvformat)
                    media.AddOption(":demux=avformat");

                var pictureGate = new object();
                FrameBuffer captured = null;
                bool failed = false;
                bool ended = false;
                player.SetVideoFormatCallbacks(buffers.Configure, null);
                player.SetVideoCallbacks(FrameBuffer.Lock, null, (opaque, picture) =>
                {
                    lock (pictureGate)
                    {
                        if (ready.IsSet)
                            return;
                        var buffer = (FrameBuffer)GCHandle.FromIntPtr(opaque).Target;
                        buffer.Copy();
                        captured = buffer;
                        ready.Set();
                    }
                });
                player.LengthChanged += (_, args) =>
                {
                    if (args.Length > 0)
                        Volatile.Write(ref duration, args.Length / 1000.0);
                };
                player.EncounteredError += (_, args) =>
                {
                    lock (pictureGate)
                    {
                        failed = true;
                        ready.Set();
                    }
                };
                player.EndReached += (_, args) =>
                {
                    lock (pictureGate)
                    {
                        ended = true;
                        ready.Set();
                    }
                };

                var clock = Stopwatch.StartNew();
                double observedPosition = 0;
                if (!player.Play(media))
                {
                    if (useAvformat)
                        return null;
                    throw new InvalidOperationException("VLC 无法打开当前集用于预览。");
                }
                // Without a per-picture timestamp only accept a frame when the VLC clock is close enough.
                const double clockTolerance = 0.10;
                try
                {
                    for (var remaining = timeout - clock.Elapsed; ; remaining = timeout - clock.Elapsed)
                    {
                        if (remaining <= TimeSpan.Zero || !ready.Wait(remaining, token))
                            return null;
                        // An input may display its opening frame before the start-time seek takes effect.
                        // Check the player clock here because native video callbacks cannot query the player.
                        var time = player.Time;
                        bool seekable = position == 0 || player.IsSeekable;
                        lock (pictureGate)
                        {
                            if (failed)
                            {
                                if (useAvformat)
                                    return null;
                                throw new InvalidOperationException("VLC 无法解码当前集用于预览。");
                            }
                            if (Duration > 0 && position >= Duration)
                                return null;
                            double difference = time / 1000.0 - position;
                            if (captured != null && Math.Abs(difference) <= clockTolerance)
                            {
                                if (!seekable)
                                    throw new InvalidOperationException("当前视频不支持定位到指定时间。");
                                observedPosition = time / 1000.0;
                                break;
                            }
                            if (ended || difference > clockTolerance)
                                return null;
                            captured = null;
                            ready.Reset();
                        }
                    }
                }
                finally { player.Stop(); }

                token.ThrowIfCancellationRequested();
                var jpeg = captured.Encode();
                return jpeg == null ? null : new AlignmentSample(observedPosition, jpeg);
            }
        }

        private void ReadFormat(CancellationToken token)
        {
            using (var media = new Media(engine, path, FromType.FromPath))
            {
                var status = media.Parse(MediaParseOptions.ParseLocal, 400, token).GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                if (status != MediaParsedStatus.Done)
                    return;
                if (media.Duration > 0)
                    Volatile.Write(ref duration, media.Duration / 1000.0);
                var tracks = media.Tracks;
                if (tracks == null || tracks.Length == 0)
                    return;
                foreach (var track in tracks)
                {
                    if (track.TrackType != TrackType.Video)
                        continue;
                    var video = track.Data.Video;
                    var width = video.Width;
                    if (video.SarNum > 0 && video.SarDen > 0)
                        width = (uint)Math.Max(1, Math.Round(width * (double)video.SarNum / video.SarDen));
                    bool rotated = video.Orientation >= VideoOrientation.LeftTop;
                    videoWidth = rotated ? video.Height : width;
                    videoHeight = rotated ? width : video.Height;
                    return;
                }
                throw new InvalidOperationException("当前文件没有可用于对齐的视频轨道。");
            }
        }

        public void Dispose()
        {
            lock (closed)
            {
                if (disposed)
                    return;
                disposed = true;
                closed.Cancel();
                closed.Dispose();
            }
            // VLC Stop can join native decoder threads. Keep it off the window thread.
            Task.Run(() =>
            {
                lock (decoderGate)
                {
                    if (timestamped != null)
                        timestamped.Dispose();
                    timestamped = null;
                    if (engine != null)
                        engine.Dispose();
                    engine = null;
                }
            });
        }

        private sealed class FrameBuffers : IDisposable
        {
            private readonly List<GCHandle> handles = new List<GCHandle>();
            private readonly uint videoWidth;
            private readonly uint videoHeight;

            public FrameBuffers(uint videoWidth, uint videoHeight)
            {
                this.videoWidth = videoWidth;
                this.videoHeight = videoHeight;
            }

            public uint Configure(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height,
                ref uint pitch, ref uint lines)
            {
                if (width == 0 || height == 0)
                    return 0;
                if (videoWidth > 0 && videoHeight > 0)
                {
                    width = videoWidth;
                    height = videoHeight;
                }
                var scale = Math.Min(1, ComparisonFrame.MaxDimension / (double)Math.Max(width, height));
                width = (uint)Math.Max(1, Math.Round(width * scale));
                height = (uint)Math.Max(1, Math.Round(height * scale));
                pitch = (width * 4 + 31) & ~31U;
                lines = height;
                var buffer = new FrameBuffer((int)width, (int)height, (int)pitch);
                var handle = GCHandle.Alloc(buffer);
                lock (handles) handles.Add(handle);
                opaque = GCHandle.ToIntPtr(handle);
                Marshal.WriteInt32(chroma, 0x32335652); // RV32 (BGR32 on little endian)
                return 1;
            }

            public void Dispose()
            {
                foreach (var handle in handles)
                {
                    ((FrameBuffer)handle.Target).Dispose();
                    handle.Free();
                }
            }
        }

        private sealed class FrameBuffer : IDisposable
        {
            private readonly int width;
            private readonly int height;
            private readonly int stride;
            private readonly IntPtr allocation;
            private readonly IntPtr aligned;
            private byte[] pixels;

            public FrameBuffer(int width, int height, int stride)
            {
                this.width = width;
                this.height = height;
                this.stride = stride;
                allocation = Marshal.AllocHGlobal(stride * height + 31);
                aligned = new IntPtr((allocation.ToInt64() + 31) & ~31L);
            }

            public static IntPtr Lock(IntPtr opaque, IntPtr planes)
            {
                var buffer = (FrameBuffer)GCHandle.FromIntPtr(opaque).Target;
                Marshal.WriteIntPtr(planes, buffer.aligned);
                return IntPtr.Zero;
            }

            public void Dispose() { Marshal.FreeHGlobal(allocation); }

            public void Copy()
            {
                pixels = new byte[stride * height];
                Marshal.Copy(aligned, pixels, 0, pixels.Length);
            }

            public byte[] Encode()
            {
                var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
                return AlignmentSample.Encode(bitmap);
            }
        }
    }
}
