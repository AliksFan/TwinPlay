using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TwinPlay
{
    internal enum PlaybackHealth : byte
    {
        Unknown, Idle, Loading, Aligning, Following, WaitingForOffset, Missing, Failed, Finished
    }

    // Uses room-issued numbers only. Free viewing does not have a shared file identity.
    internal struct PlaybackHealthKey : IEquatable<PlaybackHealthKey>
    {
        public readonly RoomMode Mode;
        public readonly long Run, Timeline, Work;

        private PlaybackHealthKey(RoomMode mode, long run, long timeline, long work)
        {
            Mode = mode;
            Run = run;
            Timeline = timeline;
            Work = work;
        }

        public static PlaybackHealthKey From(PlaybackState state)
        {
            var view = state.Viewing;
            var mode = view == null ? RoomMode.Free : view.Mode;
            long work = mode == RoomMode.Cinema ? view.CurrentCinemaEntryId :
                mode == RoomMode.ShortVideo ? view.Short.Selection : state.Slot;
            return new PlaybackHealthKey(mode, state.EpisodeRun, state.Timeline, work);
        }

        public bool Matches(PlaybackState state)
        {
            return state != null && Equals(From(state));
        }

        public bool SameWork(PlaybackHealthKey other)
        {
            return Mode == other.Mode && Run == other.Run && Work == other.Work;
        }

        public bool Equals(PlaybackHealthKey other)
        {
            return SameWork(other) && Timeline == other.Timeline;
        }

        public void Write(BinaryWriter output)
        {
            output.Write((byte)Mode);
            output.Write(Run);
            output.Write(Timeline);
            output.Write(Work);
        }

        public static PlaybackHealthKey Read(BinaryReader input)
        {
            var mode = (RoomMode)input.ReadByte();
            if (mode > RoomMode.ShortVideo)
                throw new InvalidDataException("Invalid playback status mode.");
            return new PlaybackHealthKey(mode, Wire.ReadSequence(input), Wire.ReadSequence(input), Wire.ReadSequence(input));
        }
    }

    internal sealed class PlaybackHealthSnapshot
    {
        public const double LeaseSeconds = 9;
        public const double ReportSeconds = 2;
        public readonly PlaybackHealthKey Key;
        public readonly Entry[] Entries;

        public sealed class Entry
        {
            public readonly Guid Id;
            public readonly PlaybackHealth Health;
            public readonly double ExpiresAt;

            public Entry(Guid id, PlaybackHealth health, double expiresAt)
            {
                Id = id;
                Health = health;
                ExpiresAt = expiresAt;
            }
        }

        public PlaybackHealthSnapshot(PlaybackHealthKey key, Entry[] entries)
        {
            Key = key;
            Entries = entries;
        }

        public byte[] Encode(double now)
        {
            return Wire.Encode(Message.MemberPlaybackSnapshot, output =>
            {
                Key.Write(output);
                output.Write((byte)Entries.Length);
                foreach (var entry in Entries)
                {
                    output.Write(entry.Id.ToByteArray());
                    output.Write((byte)entry.Health);
                    output.Write((ushort)Math.Min(LeaseSeconds * 1000, Math.Max(0, (entry.ExpiresAt - now) * 1000)));
                }
            });
        }

        public static PlaybackHealthSnapshot Read(BinaryReader input, double now)
        {
            var key = PlaybackHealthKey.Read(input);
            var count = input.ReadByte();
            if (count > Room.Capacity)
                throw new InvalidDataException("Invalid playback status count.");
            var entries = new Entry[count];
            var ids = new HashSet<Guid>();
            for (int i = 0; i < count; i++)
            {
                var id = Wire.ReadId(input);
                var health = ReadHealth(input);
                var milliseconds = input.ReadUInt16();
                if (id == Guid.Empty || !ids.Add(id) || milliseconds > LeaseSeconds * 1000)
                    throw new InvalidDataException("Invalid playback status entry.");
                entries[i] = new Entry(id, health, now + milliseconds / 1000.0);
            }
            Wire.RequireEnd(input);
            return new PlaybackHealthSnapshot(key, entries);
        }

        public static PlaybackHealth ReadHealth(BinaryReader input)
        {
            var health = (PlaybackHealth)input.ReadByte();
            if (health == PlaybackHealth.Unknown || health > PlaybackHealth.Finished)
                throw new InvalidDataException("Invalid playback status.");
            return health;
        }
    }

    internal sealed partial class Room
    {
        private readonly Dictionary<Guid, PlaybackHealthSnapshot.Entry> playbackHealth =
            new Dictionary<Guid, PlaybackHealthSnapshot.Entry>();
        private PlaybackHealthKey playbackHealthKey;

        // Called under the same session lock as playback and membership changes.
        public bool ReportPlaybackHealth(Guid id, PlaybackHealthKey key, PlaybackHealth health, double now)
        {
            if (!key.Matches(Playback) || !IsPresent(id))
                return false;
            ResetPlaybackHealthKey(key);
            PlaybackHealthSnapshot.Entry prior;
            bool changed = !playbackHealth.TryGetValue(id, out prior) || prior.Health != health || prior.ExpiresAt <= now;
            playbackHealth[id] = new PlaybackHealthSnapshot.Entry(id, health, now + PlaybackHealthSnapshot.LeaseSeconds);
            return changed;
        }

        private void ResetPlaybackHealthKey(PlaybackHealthKey key)
        {
            if (!key.Equals(playbackHealthKey))
                playbackHealth.Clear();
            playbackHealthKey = key;
        }

        public PlaybackHealthSnapshot GetPlaybackHealth(double now)
        {
            ResetPlaybackHealthKey(PlaybackHealthKey.From(Playback));
            return new PlaybackHealthSnapshot(playbackHealthKey,
                playbackHealth.Values.Where(entry => entry.ExpiresAt > now).ToArray());
        }
    }
}
