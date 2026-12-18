using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TwinPlay
{
    internal enum RoomMode : byte { Free, Cinema, ShortVideo }
    internal enum ShortEndBehavior : byte { Loop, AutoAdvance }

    internal sealed class RoomSettings
    {
        public readonly RoomMode Mode;
        public readonly bool DefaultCanControl;
        public readonly ShortEndBehavior ShortEnd;

        public RoomSettings(RoomMode mode = RoomMode.Free, bool defaultCanControl = false,
            ShortEndBehavior shortEnd = ShortEndBehavior.Loop)
        {
            if (mode < RoomMode.Free || mode > RoomMode.ShortVideo)
                throw new ArgumentOutOfRangeException("mode");
            if (shortEnd < ShortEndBehavior.Loop || shortEnd > ShortEndBehavior.AutoAdvance)
                throw new ArgumentOutOfRangeException("shortEnd");
            Mode = mode;
            DefaultCanControl = defaultCanControl;
            ShortEnd = shortEnd;
        }
    }

    internal sealed class RoomViewingState
    {
        public readonly RoomMode Mode;
        public readonly bool DefaultCanControl;
        public readonly CinemaPlaylist Cinema;
        public readonly long CurrentCinemaEntryId;
        public readonly bool CinemaFinished;
        public readonly ShortVideoState Short;

        public RoomViewingState(RoomMode mode, bool defaultCanControl, CinemaPlaylist cinema,
            long currentCinemaEntryId, bool cinemaFinished, ShortVideoState shortVideo)
        {
            Mode = mode;
            DefaultCanControl = defaultCanControl;
            Cinema = cinema;
            CurrentCinemaEntryId = currentCinemaEntryId;
            CinemaFinished = cinemaFinished;
            Short = shortVideo;
        }

        public bool Matches(RoomMode mode, CinemaPlaylist cinema, long currentId, bool finished, ShortVideoState shortVideo)
        {
            return Mode == mode && Cinema == cinema && CurrentCinemaEntryId == currentId &&
                CinemaFinished == finished && Short == shortVideo;
        }

        public RoomViewingState WithCinema(CinemaPlaylist cinema)
        {
            return new RoomViewingState(Mode, DefaultCanControl, cinema, CurrentCinemaEntryId, CinemaFinished, Short);
        }

        public void Write(BinaryWriter output)
        {
            output.Write((byte)Mode);
            output.Write(DefaultCanControl);
            output.Write(CurrentCinemaEntryId);
            output.Write(CinemaFinished);
            Cinema.Write(output);
            Short.Write(output);
        }

        public static RoomViewingState Read(BinaryReader input, PlaybackState playback)
        {
            var mode = (RoomMode)input.ReadByte();
            bool defaultCanControl = input.ReadBoolean();
            long id = Wire.ReadSequence(input);
            bool finished = input.ReadBoolean();
            var cinema = CinemaPlaylist.Read(input);
            if (mode < RoomMode.Free || mode > RoomMode.ShortVideo ||
                (mode == RoomMode.Cinema ? id != (finished ? 0 : cinema.At(playback.Slot).Id) : id != 0 || finished) ||
                (finished && playback.Playing))
                throw new InvalidDataException("Invalid room viewing state.");
            return new RoomViewingState(mode, defaultCanControl, cinema, id, finished, ShortVideoState.Read(input, mode, playback));
        }
    }

    internal struct CinemaEntry
    {
        public readonly long Id;
        public readonly EpisodeReference Source;

        public CinemaEntry(long id, EpisodeReference source)
        {
            Id = id;
            Source = source;
        }
    }

    internal sealed class CinemaPlaylist
    {
        private readonly CinemaEntry[] entries;
        public readonly long Version;
        // Keys are newly assigned IDs. Values identify the exact entries removed by the undone layout.
        public readonly IReadOnlyDictionary<long, long> RestoredLocalBindings;
        public int Length { get { return entries.Length; } }

        public static readonly CinemaPlaylist Empty = new CinemaPlaylist(0, new CinemaEntry[0]);

        private CinemaPlaylist(long version, CinemaEntry[] entries, Dictionary<long, long> restoredLocalBindings = null)
        {
            Version = version;
            this.entries = entries;
            RestoredLocalBindings = restoredLocalBindings;
        }

        public static CinemaPlaylist FromPlaylist(EpisodePlaylist playlist, ref long nextId, long version)
        {
            var entries = new CinemaEntry[playlist.Length];
            for (int i = 0; i < entries.Length; i++)
                if (playlist.HasVideo(i + 1))
                    entries[i] = new CinemaEntry(++nextId, playlist.At(i + 1));
            return new CinemaPlaylist(version, entries);
        }

        public CinemaEntry At(int slot)
        {
            return slot >= 1 && slot <= Length ? entries[slot - 1] : default(CinemaEntry);
        }

        public int SlotOf(long entryId)
        {
            if (entryId <= 0)
                return 0;
            return Array.FindIndex(entries, entry => entry.Id == entryId) + 1;
        }

        public int FindNext(int slot, int direction)
        {
            for (slot += direction; slot >= 1 && slot <= Length; slot += direction)
                if (At(slot).Id != 0)
                    return slot;
            return 0;
        }

        public CinemaPlaylist WithEntry(int slot, CinemaEntry entry)
        {
            var next = new CinemaEntry[Math.Max(slot, Length)];
            Array.Copy(entries, next, Length);
            next[slot - 1] = entry;
            return new CinemaPlaylist(Version + 1, next);
        }

        public CinemaPlaylist WithInserted(int slot, CinemaEntry entry)
        {
            var next = new CinemaEntry[Length + 1];
            Array.Copy(entries, next, slot - 1);
            next[slot - 1] = entry;
            Array.Copy(entries, slot - 1, next, slot, Length - slot + 1);
            return new CinemaPlaylist(Version + 1, next);
        }

        public CinemaPlaylist WithMoved(int slot, int target)
        {
            var reordered = new List<CinemaEntry>(entries);
            var entry = reordered[slot - 1];
            reordered.RemoveAt(slot - 1);
            reordered.Insert(target - 1, entry);
            return new CinemaPlaylist(Version + 1, reordered.ToArray());
        }

        public CinemaPlaylist InvalidateEdits() { return new CinemaPlaylist(Version + 1, entries); }

        public CinemaEntry[] CopyEntries() { return (CinemaEntry[])entries.Clone(); }

        // A retained ID is resolved against this exact table. Sources for new entries never contain local paths.
        public CinemaPlaylist ApplyLayout(CinemaEntry[] layout, ref long lastId, out long firstNewId)
        {
            var existing = entries.Where(entry => entry.Id != 0).ToDictionary(entry => entry.Id);
            var next = new CinemaEntry[layout.Length];
            long nextId = lastId;
            for (int i = 0; i < next.Length; i++)
            {
                var entry = layout[i];
                if (entry.Id != 0)
                {
                    if (!existing.TryGetValue(entry.Id, out next[i]))
                    {
                        firstNewId = 0;
                        return null;
                    }
                    existing.Remove(entry.Id);
                }
                else if (entry.Source.Kind != EpisodeKind.Missing)
                    next[i] = new CinemaEntry(++nextId, entry.Source);
            }
            firstNewId = nextId == lastId ? 0 : lastId + 1;
            lastId = nextId;
            return new CinemaPlaylist(Version + 1, next);
        }

        public CinemaPlaylist RestoreLayout(CinemaPlaylist previous, ref long lastId)
        {
            var currentIds = new HashSet<long>(entries.Select(entry => entry.Id));
            var layout = previous.CopyEntries();
            for (int index = 0; index < layout.Length; index++)
                if (layout[index].Id != 0 && !currentIds.Contains(layout[index].Id))
                    layout[index] = new CinemaEntry(0, layout[index].Source);
            long firstNewId;
            var restored = ApplyLayout(layout, ref lastId, out firstNewId);
            var bindings = new Dictionary<long, long>();
            for (int index = 0; index < layout.Length; index++)
            {
                var entry = restored.entries[index];
                if (entry.Id >= firstNewId && firstNewId != 0 && entry.Source.Kind == EpisodeKind.Local)
                    bindings.Add(entry.Id, previous.entries[index].Id);
            }
            return new CinemaPlaylist(restored.Version, restored.entries, bindings);
        }

        public CinemaPlaylist ReadRestoredLocalBindings(BinaryReader input)
        {
            int count = input.ReadUInt16();
            if (count > Length)
                throw new InvalidDataException("Too many restored cinema bindings.");
            var live = entries.Where(entry => entry.Id != 0).ToDictionary(entry => entry.Id);
            var bindings = new Dictionary<long, long>();
            var oldIds = new HashSet<long>();
            for (int index = 0; index < count; index++)
            {
                long newId = Wire.ReadSequence(input);
                long oldId = Wire.ReadSequence(input);
                CinemaEntry entry;
                if (oldId == 0 || oldId >= newId || live.ContainsKey(oldId) || !oldIds.Add(oldId) ||
                    bindings.ContainsKey(newId) || !live.TryGetValue(newId, out entry) || entry.Source.Kind != EpisodeKind.Local)
                    throw new InvalidDataException("Invalid restored cinema binding.");
                bindings.Add(newId, oldId);
            }
            return new CinemaPlaylist(Version, entries, bindings);
        }

        public void Write(BinaryWriter output)
        {
            output.Write(Version);
            output.Write((ushort)Length);
            foreach (var entry in entries)
            {
                output.Write(entry.Id);
                if (entry.Id != 0)
                    entry.Source.Write(output);
            }
        }

        public static CinemaPlaylist Read(BinaryReader input)
        {
            long version = Wire.ReadSequence(input);
            int count = input.ReadUInt16();
            if (count > EpisodePlaylist.MaxSlots)
                throw new InvalidDataException("Too many cinema slots.");
            var entries = new CinemaEntry[count];
            var ids = new HashSet<long>();
            for (int i = 0; i < count; i++)
            {
                long id = Wire.ReadSequence(input);
                if (id == 0)
                    continue;
                var source = EpisodeReference.Read(input);
                if (!ids.Add(id) || source.Kind == EpisodeKind.Missing)
                    throw new InvalidDataException("Invalid cinema entry.");
                entries[i] = new CinemaEntry(id, source);
            }
            return new CinemaPlaylist(version, entries);
        }
    }

    internal enum CinemaAction : byte { Set, Insert, Clear, Move, Select, Layout, UndoLayout }
    internal enum CinemaResult : byte { Applied, NeedsConfirmation, Stale, Forbidden, Unavailable }

    internal sealed class CinemaCommand
    {
        public readonly CinemaAction Action;
        public readonly int Slot;
        public readonly long EntryId;
        public readonly long ExpectedSlotId;
        public readonly EpisodeReference Source;
        public readonly long? ConfirmedEpisodeRun;
        public readonly long ExpectedVersion;
        public readonly CinemaEntry[] Entries;

        private CinemaCommand(CinemaAction action, int slot, long entryId, long expectedSlotId,
            EpisodeReference source, long? confirmedEpisodeRun, long expectedVersion = 0, CinemaEntry[] entries = null)
        {
            Action = action;
            Slot = slot;
            EntryId = entryId;
            ExpectedSlotId = expectedSlotId;
            Source = source;
            ConfirmedEpisodeRun = confirmedEpisodeRun;
            ExpectedVersion = expectedVersion;
            Entries = entries;
        }

        public static CinemaCommand Set(int slot, long expectedEntryId, EpisodeReference source)
        {
            return Place(CinemaAction.Set, slot, expectedEntryId, source);
        }

        public static CinemaCommand Insert(int slot, long expectedEntryId, EpisodeReference source)
        {
            return Place(CinemaAction.Insert, slot, expectedEntryId, source);
        }

        private static CinemaCommand Place(CinemaAction action, int slot, long expectedEntryId, EpisodeReference source)
        {
            if (slot < 1 || slot > EpisodePlaylist.MaxSlots || expectedEntryId < 0 || source.Kind == EpisodeKind.Missing)
                throw new ArgumentException("Invalid cinema placement.");
            return new CinemaCommand(action, slot, 0, expectedEntryId, source, null);
        }

        public static CinemaCommand Clear(long entryId, long? confirmedEpisodeRun = null)
        {
            if (entryId <= 0 || confirmedEpisodeRun < 0)
                throw new ArgumentException("Invalid cinema clear.");
            return new CinemaCommand(CinemaAction.Clear, 0, entryId, 0, default(EpisodeReference), confirmedEpisodeRun);
        }

        public static CinemaCommand Move(long entryId, int targetSlot, long expectedTargetId)
        {
            if (entryId <= 0 || targetSlot < 1 || targetSlot > EpisodePlaylist.MaxSlots || expectedTargetId < 0)
                throw new ArgumentException("Invalid cinema move.");
            return new CinemaCommand(CinemaAction.Move, targetSlot, entryId, expectedTargetId, default(EpisodeReference), null);
        }

        public static CinemaCommand Select(long entryId)
        {
            if (entryId <= 0)
                throw new ArgumentException("Invalid cinema selection.");
            return new CinemaCommand(CinemaAction.Select, 0, entryId, 0, default(EpisodeReference), null);
        }

        public static CinemaCommand Layout(long expectedVersion, CinemaEntry[] entries, long? confirmedEpisodeRun = null)
        {
            if (expectedVersion <= 0 || entries.Length > EpisodePlaylist.MaxSlots || confirmedEpisodeRun < 0)
                throw new ArgumentException("Invalid cinema layout.");
            return new CinemaCommand(CinemaAction.Layout, 0, 0, 0, default(EpisodeReference), confirmedEpisodeRun,
                expectedVersion, (CinemaEntry[])entries.Clone());
        }

        public static CinemaCommand UndoLayout(long expectedVersion, long expectedEpisodeRun)
        {
            if (expectedVersion <= 0 || expectedEpisodeRun < 0)
                throw new ArgumentException("Invalid cinema undo.");
            return new CinemaCommand(CinemaAction.UndoLayout, 0, 0, 0, default(EpisodeReference),
                expectedEpisodeRun, expectedVersion);
        }

        public void Write(BinaryWriter output)
        {
            output.Write((byte)Action);
            switch (Action)
            {
                case CinemaAction.Set:
                case CinemaAction.Insert:
                    output.Write((ushort)Slot);
                    output.Write(ExpectedSlotId);
                    Source.Write(output);
                    break;
                case CinemaAction.Clear:
                    output.Write(EntryId);
                    output.Write(ConfirmedEpisodeRun.GetValueOrDefault(-1));
                    break;
                case CinemaAction.Move:
                    output.Write(EntryId);
                    output.Write((ushort)Slot);
                    output.Write(ExpectedSlotId);
                    break;
                case CinemaAction.Select:
                    output.Write(EntryId);
                    break;
                case CinemaAction.UndoLayout:
                    output.Write(ExpectedVersion);
                    output.Write(ConfirmedEpisodeRun.Value);
                    break;
                case CinemaAction.Layout:
                    output.Write(ExpectedVersion);
                    output.Write(ConfirmedEpisodeRun.GetValueOrDefault(-1));
                    output.Write((ushort)Entries.Length);
                    foreach (var entry in Entries)
                    {
                        output.Write(entry.Id);
                        if (entry.Id == 0)
                            entry.Source.Write(output);
                    }
                    break;
            }
        }

        public static CinemaCommand Read(BinaryReader input)
        {
            try
            {
                switch ((CinemaAction)input.ReadByte())
                {
                    case CinemaAction.Set:
                        return Set(input.ReadUInt16(), Wire.ReadSequence(input), EpisodeReference.Read(input));
                    case CinemaAction.Insert:
                        return Insert(input.ReadUInt16(), Wire.ReadSequence(input), EpisodeReference.Read(input));
                    case CinemaAction.Clear:
                        long id = Wire.ReadSequence(input);
                        long run = input.ReadInt64();
                        return Clear(id, run == -1 ? (long?)null : run);
                    case CinemaAction.Move:
                        return Move(Wire.ReadSequence(input), input.ReadUInt16(), Wire.ReadSequence(input));
                    case CinemaAction.Select:
                        return Select(Wire.ReadSequence(input));
                    case CinemaAction.Layout:
                        return ReadLayout(input);
                    case CinemaAction.UndoLayout:
                        return UndoLayout(Wire.ReadSequence(input), Wire.ReadSequence(input));
                    default:
                        throw new InvalidDataException("Invalid cinema action.");
                }
            }
            catch (ArgumentException error) { throw new InvalidDataException("Invalid cinema command.", error); }
        }

        private static CinemaCommand ReadLayout(BinaryReader input)
        {
            long version = Wire.ReadSequence(input);
            long run = input.ReadInt64();
            int count = input.ReadUInt16();
            if (count > EpisodePlaylist.MaxSlots)
                throw new InvalidDataException("Too many cinema slots.");
            var layout = new CinemaEntry[count];
            for (int i = 0; i < count; i++)
            {
                long id = Wire.ReadSequence(input);
                layout[i] = new CinemaEntry(id, id == 0 ? EpisodeReference.Read(input) : default(EpisodeReference));
            }
            return Layout(version, layout, run == -1 ? (long?)null : run);
        }
    }
}
