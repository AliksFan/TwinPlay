using System;
using System.Globalization;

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

        private void ApplyOffset(bool reset)
        {
            if (!inRoom || holdingForSolo || source == null)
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
        }

        private void SetOffset(double value)
        {
            value = Math.Round(value, 3);
            double previous = source.Offset;
            source.Offset = value;
            ResetOffsetInput();
            if (previous != value)
            {
                UpdateAlignmentIdentity();
                webSerial++;
                webSampleAfter = 0;
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "PLAYER_OFFSET slot={0} room={1:F3} seconds={2:F3}",
                    state.Slot, state.PositionAt(PlaybackState.Now), value));
                Update(true, checkLocalState: true, moved: true);
            }
            UpdateControls();
        }

        private void UpdateAlignmentIdentity()
        {
            AlignmentIdentity = state == null ? null : new AlignmentSource(
                source == null ? Guid.Empty : Guid.NewGuid(), state.EpisodeRun, state.Slot);
            var changed = AlignmentChanged;
            if (changed != null)
                changed();
        }

        public AlignmentMedia GetAlignmentMedia()
        {
            return inRoom && AlignmentIdentity != null && source != null && source.IsAvailable
                ? new AlignmentMedia(source, AlignmentIdentity, duration) : null;
        }

        public bool TryApplyAlignment(AlignmentMedia media, double offset)
        {
            if (!inRoom || !ReferenceEquals(media.Source, source) || !media.Identity.SameAs(AlignmentIdentity) ||
                !media.Identity.Matches(state) || !source.IsAvailable || !(Math.Abs(offset) <= MaxPersonalOffset))
                return false;
            SetOffset(offset);
            return true;
        }
    }
}
