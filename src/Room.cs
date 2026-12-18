using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TwinPlay
{
    internal enum RoomPath : byte { Unknown, Host, Loopback, Lan, Radmin, Relay, Wan }

    internal sealed class Member
    {
        public readonly Guid Id;
        public string Name { get; private set; }
        public readonly bool IsHost;
        public readonly bool CanControlPlayback;
        public readonly EpisodeReference CurrentSource;
        public readonly bool CanSharePlaylist;
        public readonly bool IsReconnecting;
        public readonly RoomPath Path;
        public readonly bool RelayAttemptsExhausted;

        public Member(Guid id, string name, bool isHost, bool canControlPlayback,
            EpisodeReference currentSource = default(EpisodeReference), bool canSharePlaylist = false, bool isReconnecting = false,
            RoomPath path = RoomPath.Unknown, bool relayAttemptsExhausted = false)
        {
            Id = id;
            Name = name;
            IsHost = isHost;
            CanControlPlayback = canControlPlayback;
            CurrentSource = currentSource;
            CanSharePlaylist = canSharePlaylist;
            IsReconnecting = isReconnecting;
            Path = path;
            RelayAttemptsExhausted = relayAttemptsExhausted;
        }

        public Member WithPath(RoomPath path, bool relayAttemptsExhausted = false)
        {
            return new Member(Id, Name, IsHost, CanControlPlayback, CurrentSource, CanSharePlaylist, IsReconnecting,
                path, relayAttemptsExhausted);
        }

        public static string ValidateName(string input)
        {
            var name = input.Trim();
            if (name.Length == 0 || name.Length > 32)
                throw new ArgumentException("昵称需要 1 至 32 个字符。");

            foreach (char character in name)
            {
                if (char.IsControl(character) || char.GetUnicodeCategory(character) ==
                    System.Globalization.UnicodeCategory.Format)
                    throw new ArgumentException("昵称包含不可显示的控制字符。");
            }
            new UTF8Encoding(false, true).GetByteCount(name);
            return name;
        }
    }

    // Room membership is independent of connections and playback implementations.
    internal sealed partial class Room
    {
        public const int Capacity = 17;
        private readonly List<Member> members = new List<Member>();
        private readonly Dictionary<Guid, EpisodePlaylist> playlists = new Dictionary<Guid, EpisodePlaylist>();
        private readonly HashSet<Guid> reconnecting = new HashSet<Guid>();
        private long handledEnd = -1;
        public readonly Guid HostId;
        public PlaybackState Playback { get; private set; }

        public Room(Guid hostId, string hostName, EpisodePlaylist episodes, PlaybackState initial = null,
            RoomSettings settings = null)
            : this(hostId, hostName, episodes, initial, settings, null)
        {
        }

        public Room(Guid hostId, string hostName, EpisodePlaylist episodes, PlaybackState initial,
            RoomSettings settings, EpisodePlaylist cinemaSeed)
        {
            HostId = hostId;
            members.Add(new Member(hostId, hostName, true, true));
            playlists.Add(hostId, episodes);
            settings = settings ?? new RoomSettings();
            defaultCanControl = settings.DefaultCanControl;
            shortVideo = new ShortVideoState(settings.ShortEnd);
            cinema = settings.Mode == RoomMode.Cinema
                ? CinemaPlaylist.FromPlaylist(cinemaSeed ?? episodes, ref lastCinemaEntryId, 1)
                : CinemaPlaylist.Empty;
            mode = settings.Mode == RoomMode.Cinema ? RoomMode.Cinema : RoomMode.Free;
            Playback = WithAvailability(initial ?? new PlaybackState(0, false, 0, PlaybackState.Now, 1, 0, 0, false, 1));
            if (!SetMode(settings.Mode))
                RefreshViewing();
        }

        public EpisodePlaylist HostPlaylistForJoin() { return playlists[HostId].PublicOnly(); }

        public Room CreateHostedCopy(string name, bool defaultControl, PlaybackState displayed)
        {
            var copy = new Room(HostId, name, playlists[HostId], displayed, new RoomSettings(defaultCanControl: defaultControl))
            {
                Playback = displayed.WithViewing(null),
                mode = mode,
                modeStartedEpisodeRun = modeStartedEpisodeRun,
                cinema = cinema,
                lastCinemaEntryId = lastCinemaEntryId,
                cinemaFinished = cinemaFinished,
                handledEnd = handledEnd,
                shortVideo = shortVideo,
                shortCursor = shortCursor,
                lastShortLeader = lastShortLeader,
                savedShortPlayback = savedShortPlayback,
                savedLongPlayback = savedLongPlayback,
                savedLongMode = savedLongMode,
                savedCinemaFinished = savedCinemaFinished
            };
            copy.shortHistory.AddRange(shortHistory);
            foreach (var pair in shortReservations)
                copy.shortReservations.Add(pair.Key, pair.Value);
            copy.RefreshViewing();
            return copy;
        }

        public void SetSoloPlayhead(PlaybackState displayed)
        {
            Playback = displayed.WithViewing(Playback.Viewing);
        }

        public void RestoreSolo(EpisodePlaylist episodes, PlaybackState roomPlayback, PlaybackState continuingFree)
        {
            playlists[HostId] = episodes;
            if (continuingFree != null)
                Playback = continuingFree.WithViewing(null);
            else
            {
                var before = Playback;
                Playback = new PlaybackState(Math.Max(before.Revision, roomPlayback.Revision) + 1,
                    before.Playing, before.Position, PlaybackState.Now, before.Slot,
                    Math.Max(before.EpisodeRun, roomPlayback.EpisodeRun) + 1,
                    Math.Max(before.Timeline, roomPlayback.Timeline) + 1, before.AutoAdvance,
                    before.LastSlot, before.Rate, before.SkipIntroSeconds, viewing: before.Viewing);
                if (mode == RoomMode.ShortVideo)
                    shortVideo = new ShortVideoState(shortVideo.EndBehavior, Playback.EpisodeRun, shortVideo.Work, lastShortLeader);
            }
            Playback = WithAvailability(Playback);
            handledEnd = -1;
            RefreshViewing();
        }

        public bool Join(Guid id, string name, EpisodePlaylist episodes)
        {
            if (id == HostId || id == Guid.Empty)
                throw new InvalidDataException("Invalid guest identity.");

            var index = members.FindIndex(member => member.Id == id);
            var guest = new Member(id, name, false, index < 0 && defaultCanControl);
            if (index >= 0)
                members[index] = guest;
            else if (members.Count >= Capacity)
                return false;
            else
                members.Add(guest);
            UpdatePlaylist(id, episodes);
            return true;
        }

        public void Leave(Guid id)
        {
            members.RemoveAll(member => !member.IsHost && member.Id == id);
            reconnecting.Remove(id);
            playbackHealth.Remove(id);
            if (id != HostId && playlists.Remove(id))
            {
                Playback = WithAvailability(Playback, advanceRevision: true);
                InvalidateCinemaEditor(id);
                InvalidateShortLeader(id);
                shortPermissionFloor.Remove(id);
                shortLeadCounts.Remove(id);
            }
        }

        public void SetReconnecting(Guid id, bool waiting)
        {
            bool changed = waiting ? reconnecting.Add(id) : reconnecting.Remove(id);
            if (changed)
            {
                Playback = WithAvailability(Playback, advanceRevision: true);
                if (waiting)
                {
                    playbackHealth.Remove(id);
                    InvalidateCinemaEditor(id);
                    InvalidateShortLeader(id);
                    FenceShortPermission(id);
                }
            }
        }

        public Member[] Snapshot()
        {
            var result = new Member[members.Count];
            for (int i = 0; i < members.Count; i++)
            {
                var member = members[i];
                var playlist = playlists[member.Id];
                result[i] = new Member(member.Id, member.Name, member.IsHost, member.CanControlPlayback,
                    mode == RoomMode.Free ? playlist.At(Playback.Slot) : default(EpisodeReference),
                    playlist.CanShare, reconnecting.Contains(member.Id));
            }
            return result;
        }

        public bool SetPlaybackPermission(Guid id, bool allowed)
        {
            var index = members.FindIndex(member => !member.IsHost && member.Id == id);
            if (index < 0 || members[index].CanControlPlayback == allowed)
                return false;
            members[index] = new Member(id, members[index].Name, false, allowed);
            if (!allowed)
            {
                InvalidateCinemaEditor(id);
                InvalidateShortLeader(id);
                FenceShortPermission(id);
            }
            return true;
        }

        public bool UpdatePlaylist(Guid id, EpisodePlaylist episodes)
        {
            if (!members.Exists(member => member.Id == id))
                return false;
            EpisodePlaylist before;
            playlists.TryGetValue(id, out before);
            playlists[id] = episodes;
            Playback = WithAvailability(Playback, advanceRevision: true);
            return before == null || before.CanShare != episodes.CanShare ||
                !before.At(Playback.Slot).Equals(episodes.At(Playback.Slot));
        }

        public void MoveSoloEpisode(int slot)
        {
            var current = Playback;
            if (members.Count != 1 || mode != RoomMode.Free || slot == current.Slot || slot > playlists[HostId].Length)
                return;
            Playback = WithAvailability(new PlaybackState(current.Revision + 1, current.Playing, current.Position,
                current.Anchor, slot, current.EpisodeRun, current.Timeline, current.AutoAdvance, slot,
                current.Rate, current.SkipIntroSeconds, viewing: current.Viewing));
        }

        public EpisodePlaylist SharedPlaylist(Guid requester, Guid donor)
        {
            EpisodePlaylist playlist;
            return requester != donor && !reconnecting.Contains(donor) && playlists.TryGetValue(donor, out playlist) && playlist.CanShare
                ? playlist : null;
        }

        private PlaybackState WithAvailability(PlaybackState state, bool advanceRevision = false)
        {
            if (mode == RoomMode.Cinema)
                return state.WithAvailability(Math.Max(state.Slot, cinema.Length), cinema.FindNext(state.Slot, -1),
                    cinema.FindNext(state.Slot, 1), advanceRevision);
            if (mode == RoomMode.ShortVideo)
                return state;
            int lastSlot = state.Slot;
            var available = new List<EpisodePlaylist>();
            foreach (var entry in playlists)
            {
                if (reconnecting.Contains(entry.Key))
                    continue;
                available.Add(entry.Value);
                lastSlot = Math.Max(lastSlot, entry.Value.Length);
            }
            return state.WithAvailability(lastSlot, FindAvailableSlot(available, state.Slot, -1, lastSlot),
                FindAvailableSlot(available, state.Slot, 1, lastSlot), advanceRevision);
        }

        private static int FindAvailableSlot(List<EpisodePlaylist> available, int currentSlot, int direction, int lastSlot)
        {
            for (int slot = currentSlot + direction; slot >= 1 && slot <= lastSlot; slot += direction)
                foreach (var episodes in available)
                    if (episodes.HasVideo(slot))
                        return slot;
            return 0;
        }

        public bool ApplyPlayback(Guid id, PlaybackAction action, double value, long episodeRun)
        {
            if (!CanControl(id))
                return false;

            var current = Playback;
            bool globalSetting = action == PlaybackAction.SetAutoAdvance || action == PlaybackAction.SetRate ||
                action == PlaybackAction.SetSkipIntroSeconds;
            if (episodeRun != current.EpisodeRun &&
                (mode != RoomMode.Free || !globalSetting || episodeRun < modeStartedEpisodeRun))
                return false;
            if (mode == RoomMode.ShortVideo && (shortVideo.Work == null || shortVideo.EndStatus != ShortEndStatus.Idle ||
                action == PlaybackAction.SetAutoAdvance || action == PlaybackAction.SetSkipIntroSeconds ||
                action == PlaybackAction.SkipIntro))
                return false;
            var now = PlaybackState.Now;
            bool playing = current.Playing;
            double position = current.PositionAt(now);
            bool auto = current.AutoAdvance;
            long timeline = current.Timeline;
            double rate = current.Rate;
            int skipIntroSeconds = current.SkipIntroSeconds;
            switch (action)
            {
                case PlaybackAction.Play:
                    if (playing || cinemaFinished)
                        return false;
                    playing = true;
                    break;
                case PlaybackAction.Pause:
                    if (!playing)
                        return false;
                    playing = false;
                    break;
                case PlaybackAction.Seek:
                    if (!PlaybackState.IsValidPosition(value))
                        return false;
                    position = value;
                    timeline++;
                    break;
                case PlaybackAction.SwitchEpisode:
                    if (mode != RoomMode.Free || !(value >= 1 && value <= current.LastSlot) ||
                        value != Math.Truncate(value) || value == current.Slot)
                        return false;
                    SwitchEpisode((int)value, playing);
                    return true;
                case PlaybackAction.PreviousEpisode:
                case PlaybackAction.NextEpisode:
                    int target = action == PlaybackAction.PreviousEpisode ? current.PreviousSlot : current.NextSlot;
                    if (target == 0 || value != target)
                        return false;
                    SwitchEpisode(target, playing);
                    return true;
                case PlaybackAction.SetAutoAdvance:
                    if ((value != 0 && value != 1) || auto == (value == 1))
                        return false;
                    auto = value == 1;
                    break;
                case PlaybackAction.SetRate:
                    if (!PlaybackState.IsValidRate(value) || rate == value)
                        return false;
                    rate = value;
                    break;
                case PlaybackAction.SetSkipIntroSeconds:
                    if (!PlaybackState.IsValidSkipIntroSeconds(value) || skipIntroSeconds == value)
                        return false;
                    skipIntroSeconds = (int)value;
                    break;
                case PlaybackAction.SkipIntro:
                    if (skipIntroSeconds == 0 || !PlaybackState.IsValidPosition(position + skipIntroSeconds))
                        return false;
                    position += skipIntroSeconds;
                    timeline++;
                    break;
                case PlaybackAction.SeekRelative:
                    if (value != -5 && value != 5)
                        return false;
                    position = Math.Max(0, position + value);
                    if (!PlaybackState.IsValidPosition(position))
                        return false;
                    timeline++;
                    break;
                default:
                    return false;
            }
            Playback = new PlaybackState(current.Revision + 1, playing, position, now,
                current.Slot, current.EpisodeRun, timeline, auto, current.LastSlot, rate, skipIntroSeconds,
                current.PreviousSlot, current.NextSlot, current.Viewing);
            return true;
        }

        public bool ReportVideoEnd(Guid id, long timeline)
        {
            if (mode == RoomMode.ShortVideo)
                return false;
            var current = Playback;
            if (mode == RoomMode.Cinema)
                return ReportCinemaEnd(id, timeline);
            EpisodePlaylist episodes;
            if (!current.AutoAdvance || !current.Playing || timeline != current.Timeline || handledEnd == timeline || reconnecting.Contains(id) ||
                !playlists.TryGetValue(id, out episodes) || !episodes.HasVideo(current.Slot))
                return false;

            handledEnd = timeline;
            if (current.NextSlot == 0)
                return false;
            SwitchEpisode(current.NextSlot, true);
            return true;
        }

        private void SwitchEpisode(int slot, bool playing)
        {
            var current = Playback;
            cinemaFinished = false;
            Playback = WithAvailability(new PlaybackState(current.Revision + 1, playing, 0, PlaybackState.Now,
                slot, current.EpisodeRun + 1, current.Timeline + 1, current.AutoAdvance, slot,
                current.Rate, current.SkipIntroSeconds, viewing: current.Viewing));
            RefreshViewing();
        }
    }
}
