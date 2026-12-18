using System;
using System.Linq;

namespace TwinPlay
{
    internal sealed partial class Room
    {
        private readonly bool defaultCanControl;
        private RoomMode mode;
        private long modeStartedEpisodeRun;
        private CinemaPlaylist cinema;
        private long lastCinemaEntryId;
        private bool cinemaFinished;
        private CinemaPlaylist previousCinemaLayout;
        private Guid cinemaLayoutEditor;
        private long cinemaLayoutEpisodeRun;

        private void InvalidateCinemaEditor(Guid id)
        {
            if (cinemaLayoutEditor == id)
                previousCinemaLayout = null;
        }

        private bool IsPresent(Guid id)
        {
            return !reconnecting.Contains(id) && members.Exists(member => member.Id == id);
        }

        private bool CanControl(Guid id)
        {
            return !reconnecting.Contains(id) && members.Exists(member => member.Id == id && member.CanControlPlayback);
        }

        private void RefreshViewing()
        {
            long currentId = mode == RoomMode.Cinema && !cinemaFinished ? cinema.At(Playback.Slot).Id : 0;
            var viewing = Playback.Viewing;
            if (viewing == null || !viewing.Matches(mode, cinema, currentId, cinemaFinished, shortVideo))
                Playback = Playback.WithViewing(new RoomViewingState(mode, defaultCanControl, cinema, currentId, cinemaFinished,
                    shortVideo));
        }

        public RoomMode LongMode { get { return mode == RoomMode.ShortVideo ? savedLongMode : mode; } }
        public PlaybackState LongPlayback { get { return mode == RoomMode.ShortVideo ? savedLongPlayback : Playback; } }

        public bool SetMode(RoomMode next, EpisodePlaylist cinemaSeed = null, PlaybackState restoreFree = null)
        {
            if (next == mode || next < RoomMode.Free || next > RoomMode.ShortVideo)
                return false;
            previousCinemaLayout = null;
            var current = Playback;
            double now = PlaybackState.Now;
            if (next == RoomMode.ShortVideo)
            {
                EnterShortVideo(now);
                if (mode == RoomMode.Cinema)
                    cinema = cinema.InvalidateEdits();
                cinemaFinished = false;
                mode = next;
            }
            else
            {
                bool returning = mode == RoomMode.ShortVideo;
                var longPlayback = restoreFree ?? LongPlayback;
                double position = returning || restoreFree != null ? longPlayback.Position : longPlayback.PositionAt(now);
                var previousLongMode = returning ? savedLongMode : mode;
                if (next == RoomMode.Cinema && previousLongMode == RoomMode.Free)
                    cinema = CinemaPlaylist.FromPlaylist(cinemaSeed ?? playlists[HostId], ref lastCinemaEntryId,
                        cinema.Version + 1);
                cinemaFinished = returning && next == savedLongMode && savedCinemaFinished;
                if (returning)
                {
                    savedShortPlayback = shortVideo.Work == null ? null : current.SnapshotAt(now);
                    shortReservations.Clear();
                    shortReservationSnapshot = null;
                    shortVideo = new ShortVideoState(shortVideo.EndBehavior);
                    savedLongPlayback = null;
                }
                mode = next;
                Playback = WithAvailability(new PlaybackState(current.Revision + 1, longPlayback.Playing,
                    position, now, longPlayback.Slot, current.EpisodeRun + 1, current.Timeline + 1,
                    longPlayback.AutoAdvance, longPlayback.Slot, longPlayback.Rate, longPlayback.SkipIntroSeconds,
                    viewing: current.Viewing));
            }
            modeStartedEpisodeRun = Playback.EpisodeRun;
            RefreshViewing();
            return true;
        }

        public CinemaResult EditCinema(Guid id, CinemaCommand command, out long assignedEntryId)
        {
            assignedEntryId = 0;
            if (!CanControl(id))
                return CinemaResult.Forbidden;
            if (mode != RoomMode.Cinema)
                return CinemaResult.Unavailable;

            if (command.Action == CinemaAction.Layout)
                return EditCinemaLayout(id, command, out assignedEntryId);
            if (command.Action == CinemaAction.UndoLayout)
                return UndoCinemaLayout(id, command);

            var current = Playback;
            long currentId = current.Viewing.CurrentCinemaEntryId;
            int slot = cinema.SlotOf(command.EntryId);
            int target = command.Slot;
            if (command.EntryId != 0 && slot == 0 ||
                target != 0 && cinema.At(target).Id != command.ExpectedSlotId)
                return CinemaResult.Stale;

            switch (command.Action)
            {
                case CinemaAction.Set:
                    if (currentId != 0 && command.ExpectedSlotId == currentId)
                        return CinemaResult.Unavailable;
                    assignedEntryId = ++lastCinemaEntryId;
                    cinema = cinema.WithEntry(target, new CinemaEntry(assignedEntryId, command.Source));
                    break;
                case CinemaAction.Insert:
                    if (cinema.Length == EpisodePlaylist.MaxSlots || target > cinema.Length + 1)
                        return CinemaResult.Unavailable;
                    assignedEntryId = ++lastCinemaEntryId;
                    cinema = cinema.WithInserted(target, new CinemaEntry(assignedEntryId, command.Source));
                    break;
                case CinemaAction.Move:
                    if (target > cinema.Length || target == slot)
                        return CinemaResult.Unavailable;
                    cinema = cinema.WithMoved(slot, target);
                    break;
                case CinemaAction.Clear:
                    if (command.ConfirmedEpisodeRun.HasValue &&
                        (command.EntryId != currentId || command.ConfirmedEpisodeRun.Value != current.EpisodeRun))
                        return CinemaResult.Stale;
                    if (command.EntryId == currentId && !command.ConfirmedEpisodeRun.HasValue)
                        return CinemaResult.NeedsConfirmation;
                    cinema = cinema.WithEntry(slot, default(CinemaEntry));
                    if (command.EntryId == currentId)
                    {
                        AdvanceCinema(slot);
                        return CinemaResult.Applied;
                    }
                    break;
                case CinemaAction.Select:
                    if (command.EntryId == currentId)
                        return CinemaResult.Unavailable;
                    SwitchEpisode(slot, current.Playing);
                    return CinemaResult.Applied;
                default:
                    return CinemaResult.Unavailable;
            }

            int currentSlot = currentId != 0 ? cinema.SlotOf(currentId) : current.Slot;
            bool filledCurrent = currentId == 0 && cinema.At(currentSlot).Id != 0 && !cinemaFinished;
            Playback = WithAvailability(new PlaybackState(current.Revision + 1, current.Playing,
                current.Position, current.Anchor, currentSlot, current.EpisodeRun + (filledCurrent ? 1 : 0),
                current.Timeline + (filledCurrent ? 1 : 0), current.AutoAdvance, currentSlot,
                current.Rate, current.SkipIntroSeconds, viewing: current.Viewing));
            RefreshViewing();
            return CinemaResult.Applied;
        }

        private CinemaResult EditCinemaLayout(Guid id, CinemaCommand command, out long firstNewId)
        {
            firstNewId = 0;
            if (command.ExpectedVersion != cinema.Version)
                return CinemaResult.Stale;

            var current = Playback;
            long currentId = current.Viewing.CurrentCinemaEntryId;
            bool removesCurrent = currentId != 0 && !command.Entries.Any(entry => entry.Id == currentId);
            if (command.ConfirmedEpisodeRun.HasValue &&
                (!removesCurrent || command.ConfirmedEpisodeRun.Value != current.EpisodeRun))
                return CinemaResult.Stale;
            if (removesCurrent && !command.ConfirmedEpisodeRun.HasValue)
                return CinemaResult.NeedsConfirmation;

            var updated = cinema.ApplyLayout(command.Entries, ref lastCinemaEntryId, out firstNewId);
            if (updated == null)
                return CinemaResult.Stale;
            previousCinemaLayout = cinema;
            cinemaLayoutEditor = id;
            InstallCinemaLayout(updated, current, currentId, removesCurrent);
            cinemaLayoutEpisodeRun = Playback.EpisodeRun;
            return CinemaResult.Applied;
        }

        private CinemaResult UndoCinemaLayout(Guid id, CinemaCommand command)
        {
            var current = Playback;
            if (previousCinemaLayout == null || cinemaLayoutEditor != id || command.ExpectedVersion != cinema.Version ||
                previousCinemaLayout.Version + 1 != cinema.Version || command.ConfirmedEpisodeRun != current.EpisodeRun ||
                cinemaLayoutEpisodeRun != current.EpisodeRun)
                return CinemaResult.Stale;

            long currentId = current.Viewing.CurrentCinemaEntryId;
            var restored = cinema.RestoreLayout(previousCinemaLayout, ref lastCinemaEntryId);
            previousCinemaLayout = null;
            InstallCinemaLayout(restored, current, currentId, currentId != 0 && restored.SlotOf(currentId) == 0);
            return CinemaResult.Applied;
        }

        private void InstallCinemaLayout(CinemaPlaylist updated, PlaybackState current, long currentId, bool removesCurrent)
        {
            cinema = updated;
            if (removesCurrent)
            {
                // A shortened replacement may put the next unplayed entry into the old current slot.
                int next = cinema.At(current.Slot).Id != 0 ? current.Slot : cinema.FindNext(current.Slot, 1);
                AdvanceCinema(current.Slot, next, current.Playing);
            }
            else if (currentId == 0 && !cinemaFinished && cinema.At(current.Slot).Id != 0)
                SwitchEpisode(current.Slot, current.Playing);
            else
            {
                int slot = currentId == 0 ? current.Slot : cinema.SlotOf(currentId);
                Playback = WithAvailability(new PlaybackState(current.Revision + 1, current.Playing,
                    current.Position, current.Anchor, slot, current.EpisodeRun, current.Timeline,
                    current.AutoAdvance, slot, current.Rate, current.SkipIntroSeconds, viewing: current.Viewing));
                RefreshViewing();
            }
        }

        private bool ReportCinemaEnd(Guid id, long timeline)
        {
            var current = Playback;
            if (!current.AutoAdvance || !current.Playing || timeline != current.Timeline ||
                current.Viewing.CurrentCinemaEntryId == 0 || !IsPresent(id))
                return false;
            AdvanceCinema(current.Slot);
            return true;
        }

        private void AdvanceCinema(int slot, int? successor = null, bool playing = true)
        {
            int next = successor ?? cinema.FindNext(slot, 1);
            SwitchEpisode(next != 0 ? next : slot, next != 0 && playing);
            if (next == 0)
            {
                cinemaFinished = true;
                RefreshViewing();
            }
        }
    }
}
