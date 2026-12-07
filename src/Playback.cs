using System;
using System.Diagnostics;
using System.Globalization;

namespace TwinPlay
{
    internal enum PlaybackAction : byte
    {
        Play = 1, Pause, Seek, SwitchEpisode, SetAutoAdvance,
        SetRate, SetSkipIntroSeconds, SkipIntro, SeekRelative, PreviousEpisode, NextEpisode
    }

    internal sealed class PlaybackState
    {
        public readonly long Revision;
        public readonly bool Playing;
        public readonly double Position;
        public readonly double Anchor;
        public readonly int Slot;
        public readonly long EpisodeRun;
        public readonly long Timeline;
        public readonly bool AutoAdvance;
        public readonly int LastSlot;
        public readonly int PreviousSlot;
        public readonly int NextSlot;
        public readonly double Rate;
        public readonly int SkipIntroSeconds;
        public readonly RoomViewingState Viewing;
        public const int MaxSkipIntroSeconds = 3600;

        public PlaybackState(long revision, bool playing, double position, double anchor,
            int slot, long episodeRun, long timeline, bool autoAdvance, int lastSlot,
            double rate = 1, int skipIntroSeconds = 90, int previousSlot = 0, int nextSlot = 0,
            RoomViewingState viewing = null)
        {
            Revision = revision;
            Playing = playing;
            Position = position;
            Anchor = anchor;
            Slot = slot;
            EpisodeRun = episodeRun;
            Timeline = timeline;
            AutoAdvance = autoAdvance;
            LastSlot = lastSlot;
            PreviousSlot = previousSlot;
            NextSlot = nextSlot;
            Rate = rate;
            SkipIntroSeconds = skipIntroSeconds;
            Viewing = viewing;
        }

        public static double Now
        {
            get { return (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency; }
        }

        public double PositionAt(double now)
        {
            return Position + (Playing ? Math.Max(0, now - Anchor) * Rate : 0);
        }

        public PlaybackState AtLocalAnchor(double anchor)
        {
            return new PlaybackState(Revision, Playing, Position, anchor, Slot, EpisodeRun, Timeline,
                AutoAdvance, LastSlot, Rate, SkipIntroSeconds, PreviousSlot, NextSlot, Viewing);
        }

        public PlaybackState SnapshotAt(double now)
        {
            return new PlaybackState(Revision, Playing, PositionAt(now), now, Slot, EpisodeRun, Timeline,
                AutoAdvance, LastSlot, Rate, SkipIntroSeconds, PreviousSlot, NextSlot, Viewing);
        }

        public PlaybackState WithAvailability(int lastSlot, int previousSlot, int nextSlot, bool advanceRevision)
        {
            if (lastSlot == LastSlot && previousSlot == PreviousSlot && nextSlot == NextSlot)
                return this;
            return new PlaybackState(Revision + (advanceRevision ? 1 : 0), Playing, Position, Anchor,
                Slot, EpisodeRun, Timeline, AutoAdvance, lastSlot, Rate, SkipIntroSeconds, previousSlot, nextSlot, Viewing);
        }

        public PlaybackState PausedAt(double position)
        {
            return WithPlayhead(position, false);
        }

        public PlaybackState WithPlayhead(double position, bool playing)
        {
            return new PlaybackState(Revision + 1, playing, position, Now, Slot, EpisodeRun, Timeline,
                AutoAdvance, LastSlot, Rate, SkipIntroSeconds, PreviousSlot, NextSlot, Viewing);
        }

        public PlaybackState WithViewing(RoomViewingState viewing)
        {
            return Viewing == viewing ? this : new PlaybackState(Revision, Playing, Position, Anchor, Slot,
                EpisodeRun, Timeline, AutoAdvance, LastSlot, Rate, SkipIntroSeconds, PreviousSlot, NextSlot, viewing);
        }

        public static bool IsValidRate(double rate)
        {
            return rate == 0.5 || rate == 0.75 || rate == 1 || rate == 1.25 ||
                rate == 1.5 || rate == 1.75 || rate == 2;
        }

        public static bool IsValidSkipIntroSeconds(double seconds)
        {
            return seconds >= 0 && seconds <= MaxSkipIntroSeconds && seconds == Math.Truncate(seconds);
        }

        public static bool IsValidPosition(double position)
        {
            return position >= 0 && position < TimeSpan.MaxValue.TotalSeconds;
        }

        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "revision={0} playing={1} position={2:F3} slot={3} episodeRun={4} timeline={5} autoAdvance={6} lastSlot={7} rate={8} skipIntroSeconds={9}",
                Revision, Playing, Position, Slot, EpisodeRun, Timeline, AutoAdvance, LastSlot, Rate, SkipIntroSeconds);
        }
    }
}
