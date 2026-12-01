using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TwinPlay
{
    // VLC's display callback has no presentation timestamp. Use the Windows source reader
    // when it can open the file so the decoded pixels can be paired with their media time.
    internal sealed class TimestampedFilePreview : IDisposable
    {
        private const int VideoStream = -4;
        private const int AllStreams = -2;
        private const int ReaderError = 1;
        private const int EndOfStream = 2;
        private const int CurrentMediaTypeChanged = 32;
        private const int StreamGap = 256;
        private const int GetSampleDurationSlot = 37;
        private const int ConvertToContiguousBufferSlot = 41;

        private static Guid videoProcessing = new Guid("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
        private static Guid majorType = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static Guid subtype = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static Guid video = new Guid("73646976-0000-0010-8000-00aa00389b71");
        private static Guid rgb32 = new Guid("00000016-0000-0010-8000-00aa00389b71");
        private static Guid frameSize = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
        private static Guid defaultStride = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static Guid pixelAspect = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        private static Guid rotation = new Guid("c380465d-2271-428c-9b83-ecea3b4a85c1");
        private static Guid displayAperture = new Guid("d7388766-18fe-48c6-a177-ee894867c8c4");
        private static Guid geometricAperture = new Guid("66758743-7e5f-400d-980a-aa8596c85696");

        private SourceReader reader;
        private int width;
        private int height;
        private int stride;
        private double aspect = 1;
        private int angle;
        private Int32Rect visible;

        public TimestampedFilePreview(string path)
        {
            Check(MFStartup(0x00020070, 1));
            Attributes options = null;
            IntPtr mediaType = IntPtr.Zero;
            try
            {
                Check(MFCreateAttributes(out options, 1));
                Check(options.SetUInt32(ref videoProcessing, 1));
                Check(MFCreateSourceReaderFromURL(path, options, out reader));
                Check(reader.SetStreamSelection(AllStreams, false));
                Check(reader.SetStreamSelection(VideoStream, true));
                Check(MFCreateMediaType(out mediaType));
                var attributes = (Attributes)Marshal.GetTypedObjectForIUnknown(mediaType, typeof(Attributes));
                try
                {
                    Check(attributes.SetGuid(ref majorType, ref video));
                    Check(attributes.SetGuid(ref subtype, ref rgb32));
                    Check(reader.SetCurrentMediaType(VideoStream, IntPtr.Zero, mediaType));
                }
                finally { Marshal.ReleaseComObject(attributes); }
                ReadFormat();
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                if (mediaType != IntPtr.Zero)
                    Marshal.Release(mediaType);
                if (options != null)
                    Marshal.ReleaseComObject(options);
            }
        }

        public AlignmentSample Read(double position, TimeSpan timeout, CancellationToken token)
        {
            if (position >= long.MaxValue / (double)TimeSpan.TicksPerSecond)
                return null;
            var watch = Stopwatch.StartNew();
            long target = (long)Math.Round(position * TimeSpan.TicksPerSecond);
            var timeFormat = Guid.Empty;
            var seek = new PropVariant { Type = 20, Value = target }; // VT_I8, in 100 ns units.
            Check(reader.SetCurrentPosition(ref timeFormat, ref seek));
            IntPtr previous = IntPtr.Zero;
            try
            {
                while (watch.Elapsed < timeout)
                {
                    token.ThrowIfCancellationRequested();
                    uint flags;
                    long timestamp;
                    IntPtr sample;
                    Check(reader.ReadSample(VideoStream, 0, IntPtr.Zero, out flags, out timestamp, out sample));
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if ((flags & ReaderError) != 0)
                            return null;
                        bool formatChanged = (flags & CurrentMediaTypeChanged) != 0;
                        if (formatChanged || (flags & StreamGap) != 0 && timestamp <= target)
                        {
                            if (previous != IntPtr.Zero)
                                Marshal.Release(previous);
                            previous = IntPtr.Zero;
                        }
                        if (formatChanged)
                            ReadFormat();
                        if (sample != IntPtr.Zero && timestamp > target)
                        {
                            if (previous != IntPtr.Zero)
                                return Encode(previous, position);
                            double actual = timestamp / (double)TimeSpan.TicksPerSecond;
                            return actual - position <= 0.12 ? Encode(sample, actual) : null;
                        }
                        if (sample != IntPtr.Zero)
                        {
                            long duration;
                            var getDuration = Method<ReadDuration>(sample, GetSampleDurationSlot);
                            if (timestamp == target || getDuration(sample, out duration) >= 0 && duration > target - timestamp)
                                return Encode(sample, position);
                            if (previous != IntPtr.Zero)
                                Marshal.Release(previous);
                            previous = sample;
                            sample = IntPtr.Zero;
                        }
                        if ((flags & EndOfStream) != 0)
                            return null;
                    }
                    finally
                    {
                        if (sample != IntPtr.Zero)
                            Marshal.Release(sample);
                    }
                }
                return null;
            }
            finally
            {
                if (previous != IntPtr.Zero)
                    Marshal.Release(previous);
            }
        }

        private void ReadFormat()
        {
            Attributes media;
            Check(reader.GetCurrentMediaType(VideoStream, out media));
            try
            {
                long dimensions, sampleAspect;
                int rawRotation;
                Check(media.GetUInt64(ref frameSize, out dimensions));
                width = (int)(dimensions >> 32);
                height = (int)dimensions;
                if (width <= 0 || height <= 0 || (long)width * height > 40000000)
                    throw new NotSupportedException("Unsupported video dimensions.");
                if (media.GetUInt32(ref defaultStride, out stride) < 0)
                    Check(MFGetStrideForBitmapInfoHeader(22, width, out stride));

                Attributes native;
                if (reader.GetNativeMediaType(VideoStream, 0, out native) < 0)
                    native = null;
                try
                {
                    visible = (ReadAperture(media) ?? (native == null ? null : ReadAperture(native))).GetValueOrDefault();
                    if (visible.IsEmpty && native != null && native.GetUInt64(ref frameSize, out dimensions) >= 0)
                        visible = ValidArea(0, 0, (int)(dimensions >> 32), (int)dimensions).GetValueOrDefault();
                    if (visible.IsEmpty)
                        visible = new Int32Rect(0, 0, width, height);

                    var hasAspect = media.GetUInt64(ref pixelAspect, out sampleAspect) >= 0 ||
                        native != null && native.GetUInt64(ref pixelAspect, out sampleAspect) >= 0;
                    aspect = hasAspect && (sampleAspect >> 32) > 0 && (uint)sampleAspect > 0
                        ? (sampleAspect >> 32) / (double)(uint)sampleAspect : 1;
                    var hasRotation = media.GetUInt32(ref rotation, out rawRotation) >= 0 ||
                        native != null && native.GetUInt32(ref rotation, out rawRotation) >= 0;
                    angle = hasRotation ? rawRotation : 0;
                }
                finally { if (native != null) Marshal.ReleaseComObject(native); }
            }
            finally { Marshal.ReleaseComObject(media); }
        }

        private Int32Rect? ReadAperture(Attributes media)
        {
            var bytes = new byte[16]; // MFVideoArea: two MFOffset values followed by SIZE.
            int length;
            if ((media.GetBlob(ref displayAperture, bytes, bytes.Length, out length) < 0 || length != bytes.Length) &&
                (media.GetBlob(ref geometricAperture, bytes, bytes.Length, out length) < 0 || length != bytes.Length))
                return null;
            return ValidArea(BitConverter.ToInt16(bytes, 2), BitConverter.ToInt16(bytes, 6),
                BitConverter.ToInt32(bytes, 8), BitConverter.ToInt32(bytes, 12));
        }

        private Int32Rect? ValidArea(int x, int y, int w, int h)
        {
            return x >= 0 && y >= 0 && w > 0 && h > 0 && w <= width - x && h <= height - y
                ? (Int32Rect?)new Int32Rect(x, y, w, h) : null;
        }

        private AlignmentSample Encode(IntPtr sample, double position)
        {
            MediaBuffer buffer;
            Check(Method<ReadBuffer>(sample, ConvertToContiguousBufferSlot)(sample, out buffer));
            try
            {
                var buffer2D = buffer as Buffer2D;
                IntPtr top;
                int pitch;
                if (buffer2D != null)
                    Check(buffer2D.Lock2D(out top, out pitch));
                else
                {
                    int bytes;
                    Check(buffer.Lock(out top, IntPtr.Zero, out bytes));
                    pitch = stride;
                    if (Math.Abs((long)pitch) * height > bytes)
                    {
                        buffer.Unlock();
                        return null;
                    }
                    if (pitch < 0)
                        top = IntPtr.Add(top, -pitch * (height - 1));
                }
                try
                {
                    int line = width * 4;
                    if (Math.Abs((long)pitch) < line)
                        return null;
                    var pixels = new byte[line * height];
                    for (int row = 0; row < height; row++)
                        Marshal.Copy(IntPtr.Add(top, row * pitch), pixels, row * line, line);
                    BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, line);
                    if (visible.Width != width || visible.Height != height)
                        bitmap = new CroppedBitmap(bitmap, visible);
                    double scale = Math.Min(1, ComparisonFrame.MaxDimension / Math.Max(visible.Width * aspect, visible.Height));
                    var transform = new TransformGroup();
                    transform.Children.Add(new ScaleTransform(scale * aspect, scale));
                    transform.Children.Add(new RotateTransform(angle));
                    bitmap = new TransformedBitmap(bitmap, transform);
                    var jpeg = AlignmentSample.Encode(bitmap);
                    return jpeg == null ? null : new AlignmentSample(position, jpeg);
                }
                finally
                {
                    if (buffer2D != null) buffer2D.Unlock2D();
                    else buffer.Unlock();
                }
            }
            finally { Marshal.ReleaseComObject(buffer); }
        }

        public void Dispose()
        {
            if (reader != null)
            {
                Marshal.ReleaseComObject(reader);
                reader = null;
            }
            MFShutdown();
        }

        private static void Check(int result) { Marshal.ThrowExceptionForHR(result); }

        // IMFSample extends IMFAttributes. Bind its two methods by their documented vtable slots.
        private static T Method<T>(IntPtr instance, int slot) where T : class
        {
            var table = Marshal.ReadIntPtr(instance);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), typeof(T));
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReadDuration(IntPtr sample, out long duration);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReadBuffer(IntPtr sample, [MarshalAs(UnmanagedType.Interface)] out MediaBuffer buffer);

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort Type;
            [FieldOffset(8)] public long Value;
        }

        [DllImport("mfplat.dll")]
        private static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll")]
        private static extern int MFShutdown();
        [DllImport("mfplat.dll")]
        private static extern int MFCreateAttributes(out Attributes attributes, int initialSize);
        [DllImport("mfplat.dll")]
        private static extern int MFCreateMediaType(out IntPtr type);
        [DllImport("mfplat.dll")]
        private static extern int MFGetStrideForBitmapInfoHeader(int format, int width, out int stride);
        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int MFCreateSourceReaderFromURL(string path, Attributes options, out SourceReader reader);

        [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface SourceReader
        {
            void GetStreamSelection();
            [PreserveSig] int SetStreamSelection(int stream, [MarshalAs(UnmanagedType.Bool)] bool enabled);
            [PreserveSig] int GetNativeMediaType(int stream, int index, out Attributes type);
            [PreserveSig] int GetCurrentMediaType(int stream, out Attributes type);
            [PreserveSig] int SetCurrentMediaType(int stream, IntPtr reserved, IntPtr type);
            [PreserveSig] int SetCurrentPosition(ref Guid format, ref PropVariant position);
            [PreserveSig] int ReadSample(int stream, int control, IntPtr actualStream, out uint flags, out long time, out IntPtr sample);
        }

        [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface Attributes
        {
            void GetItem();
            void GetItemType();
            void CompareItem();
            void Compare();
            [PreserveSig] int GetUInt32(ref Guid key, out int value);
            [PreserveSig] int GetUInt64(ref Guid key, out long value);
            void GetDouble();
            void GetGuid();
            void GetStringLength();
            void GetString();
            void GetAllocatedString();
            void GetBlobSize();
            [PreserveSig] int GetBlob(ref Guid key, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)]
                byte[] bytes, int capacity, out int length);
            void GetAllocatedBlob();
            void GetUnknown();
            void SetItem();
            void DeleteItem();
            void DeleteAllItems();
            [PreserveSig] int SetUInt32(ref Guid key, int value);
            void SetUInt64();
            void SetDouble();
            [PreserveSig] int SetGuid(ref Guid key, ref Guid value);
        }

        [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface MediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr data, IntPtr maxLength, out int currentLength);
            [PreserveSig] int Unlock();
        }

        [ComImport, Guid("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface Buffer2D
        {
            [PreserveSig] int Lock2D(out IntPtr top, out int pitch);
            [PreserveSig] int Unlock2D();
        }
    }
}
