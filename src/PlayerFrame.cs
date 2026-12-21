using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        internal const double MaxPersonalOffset = 86400;
        private bool offsetInvalid;
        public PlaybackState AlignmentState { get { return state; } }
        public AlignmentSource AlignmentIdentity { get; private set; }
        public event Action AlignmentChanged;

        private double PersonalOffset { get { return !inRoom || source == null ? 0 : source.Offset; } }

        internal static string SignedOffset(double seconds)
        {
            return seconds.ToString("+0.###;-0.###;0", CultureInfo.InvariantCulture);
        }

        private void ResetOffsetInput()
        {
            offsetInvalid = false;
            offsetInput.Text = SignedOffset(PersonalOffset);
        }

        private void SeekRoom(double localPosition)
        {
            request(PlaybackAction.Seek, Math.Max(0, localPosition - PersonalOffset), state.EpisodeRun);
        }

        internal string ManualOffsetUnavailable
        {
            get
            {
                if (!inRoom)
                    return "加入房间后可以调整个人偏移。";
                if (IsShortVideo || holdingForSolo)
                    return "当前观看状态暂不可调整个人偏移。";
                return AlignmentIdentity == null || AlignmentIdentity.Id == Guid.Empty ? "请先打开本机当前集的视频。" : null;
            }
        }

        private void ApplyOffset(bool reset)
        {
            if (ManualOffsetUnavailable != null || !source.IsAvailable)
                return;
            double value = 0;
            if (!reset && !(double.TryParse(offsetInput.Text.Trim().Replace('−', '-'),
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out value) && Math.Abs(value) <= MaxPersonalOffset))
            {
                offsetInvalid = true;
                UpdateControls();
                return;
            }
            SetOffset(value);
            CompleteGuide(GuideTopic.Alignment);
        }

        private void SetOffset(double value, bool follow = false)
        {
            value = Math.Round(value, 3);
            double previous = source.Offset;
            source.Offset = value;
            ResetOffsetInput();
            if (previous != value)
            {
                UpdateAlignmentIdentity();
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "PLAYER_OFFSET slot={0} room={1:F3} seconds={2:F3}",
                    state.Slot, state.PositionAt(PlaybackState.Now), value));
            }
            if (previous != value || follow)
            {
                BeginPlaybackAlignment();
                webSerial++;
                webSampleAfter = 0;
                Update(true, checkLocalState: true, moved: true);
            }
            UpdateControls();
        }

        private void UpdateAlignmentIdentity()
        {
            AlignmentIdentity = state == null ? null : new AlignmentSource(
                source == null || !source.IsAvailable ? Guid.Empty : Guid.NewGuid(), state.EpisodeRun, state.Slot);
            var changed = AlignmentChanged;
            if (changed != null)
                changed();
        }

        public AlignmentMedia GetAlignmentMedia()
        {
            return inRoom && !waitingForWebView && AlignmentIdentity != null && source != null && source.IsAvailable
                ? new AlignmentMedia(source, AlignmentIdentity, duration) : null;
        }

        public bool TryApplyAlignment(AlignmentMedia media, double offset)
        {
            if (!inRoom || !ReferenceEquals(media.Source, source) || !media.Identity.SameAs(AlignmentIdentity) ||
                !media.Identity.Matches(state) || !source.IsAvailable || !(Math.Abs(offset) <= MaxPersonalOffset))
                return false;
            SetOffset(offset, follow: true);
            CompleteGuide(GuideTopic.Alignment);
            return true;
        }

        public async Task<ComparisonFrame> CaptureAlignmentReferenceAsync(AlignmentRequest request, CancellationToken token)
        {
            var snapshot = state;
            if (!inRoom || holdingForSolo || duration <= 0 || cover.IsVisible ||
                !request.Source.SameAs(AlignmentIdentity) || !request.Source.Matches(snapshot))
                return null;

            var serial = webSerial;
            var generation = mediaGeneration;
            var start = PlaybackState.Now;
            double roomPosition = snapshot.PositionAt(start);
            AlignmentSample sample = null;
            if (web != null)
            {
                var read = web.CaptureAsync(serial);
                if (await Task.WhenAny(read, Task.Delay(1500, token)) == read)
                {
                    sample = await read;
                    // The official page captures inside its JS call, between the two reads of the host clock.
                    var finish = PlaybackState.Now;
                    if (finish - start > 0.45)
                        return null;
                    roomPosition = snapshot.PositionAt((start + finish) / 2);
                }
            }
            else if (player != null)
            {
                var active = player;
                double local = active.Time / 1000.0;
                uint width = 0, height = 0;
                if (!PlaybackState.IsValidPosition(local) || active.VoutCount == 0 || !active.Size(0, ref width, ref height))
                    return null;
                start = PlaybackState.Now;
                sample = await CaptureVlcReferenceAsync(active, local, width, height, token);
                var finish = PlaybackState.Now;
                if (snapshot.Playing && finish - start > 0.45)
                    return null;
                roomPosition = snapshot.PositionAt((start + finish) / 2);
            }

            token.ThrowIfCancellationRequested();
            return sample == null || !PlaybackState.IsValidPosition(roomPosition) || state == null || state.Timeline != snapshot.Timeline ||
                state.Playing != snapshot.Playing || state.Rate != snapshot.Rate ||
                serial != webSerial || generation != mediaGeneration || !request.Source.SameAs(AlignmentIdentity)
                ? null : new ComparisonFrame(request.Id, roomPosition, sample.Position, sample.Jpeg);
        }

        private static async Task<AlignmentSample> CaptureVlcReferenceAsync(LibVLCSharp.Shared.MediaPlayer active,
            double local, uint width, uint height, CancellationToken token)
        {
            var folder = Path.Combine(Path.GetTempPath(), "TwinPlay-reference-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(folder, "frame.png");
            Directory.CreateDirectory(folder);
            var captured = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<LibVLCSharp.Shared.MediaPlayerSnapshotTakenEventArgs> onSnapshot = (_, args) =>
            {
                if (string.Equals(path, args.Filename, StringComparison.OrdinalIgnoreCase))
                    captured.TrySetResult(true);
            };
            try
            {
                active.SnapshotTaken += onSnapshot;
                uint max = ComparisonFrame.MaxDimension;
                if (!active.TakeSnapshot(0, path, width >= height ? Math.Min(max, width) : 0,
                    width >= height ? 0 : Math.Min(max, height)))
                    return null;

                // Wait for libVLC to finish writing even if the guest cancels. The file is private to this capture.
                if (await Task.WhenAny(captured.Task, Task.Delay(900)) != captured.Task)
                    return null;
                token.ThrowIfCancellationRequested();
                BitmapSource bitmap;
                using (var file = File.OpenRead(path))
                    bitmap = BitmapFrame.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var jpeg = AlignmentSample.Encode(bitmap);
                return jpeg == null ? null : new AlignmentSample(local, jpeg);
            }
            finally
            {
                try { active.SnapshotTaken -= onSnapshot; }
                catch (ObjectDisposedException) { }
                try
                {
                    File.Delete(path);
                    Directory.Delete(folder);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
