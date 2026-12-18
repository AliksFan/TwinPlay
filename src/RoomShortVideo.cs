using System;
using System.Collections.Generic;
using System.Linq;

namespace TwinPlay
{
    internal sealed partial class Room
    {
        private ShortVideoState shortVideo;
        private readonly List<ShortWork> shortHistory = new List<ShortWork>();
        private int shortCursor = -1;
        private Guid lastShortLeader;
        private PlaybackState savedShortPlayback;
        private readonly Dictionary<Guid, long> shortPermissionFloor = new Dictionary<Guid, long>();
        private readonly Dictionary<Guid, ShortReservation> shortReservations = new Dictionary<Guid, ShortReservation>();
        private ShortReservations shortReservationSnapshot;
        private readonly Dictionary<Guid, int> shortLeadCounts = new Dictionary<Guid, int>();
        private Guid shortChangeActor;
        private Guid shortChangeToken;
        private PlaybackState savedLongPlayback;
        private RoomMode savedLongMode;
        private bool savedCinemaFinished;

        public ShortReservations GetShortReservations()
        {
            long selection = mode == RoomMode.ShortVideo ? shortVideo.Selection : 0;
            var controllers = selection == 0 ? new Guid[0] : members.Where(member => CanControl(member.Id))
                .OrderByDescending(member => member.Id == lastShortLeader)
                .ThenByDescending(member => shortLeadCounts.ContainsKey(member.Id) ? shortLeadCounts[member.Id] : 0)
                .Select(member => member.Id).ToArray();
            if (shortReservationSnapshot == null || shortReservationSnapshot.Selection != selection ||
                !shortReservationSnapshot.Controllers.SequenceEqual(controllers))
                shortReservationSnapshot = new ShortReservations(selection, shortReservations.Values.ToArray(),
                    selection == 0 ? new ShortWork[0] : shortHistory.Skip(RecentShortStart).ToArray(),
                    selection != 0 && shortCursor > 0, controllers,
                    selection == 0 ? new ShortWork[0] : shortHistory.Take(shortCursor < 0 ? 0 : shortCursor).Reverse().Take(2).ToArray(),
                    selection == 0 ? new ShortWork[0] : shortHistory.Skip(shortCursor + 1).Take(ShortReservations.ForwardLimit).ToArray(),
                    selection == 0 ? Guid.Empty : shortChangeActor, selection == 0 ? Guid.Empty : shortChangeToken);
            return shortReservationSnapshot;
        }

        private int RecentShortStart { get { return Math.Max(0, shortHistory.Count - ShortReservations.RecentLimit); } }

        private bool WasRecentlyAdopted(ShortWork work)
        {
            return shortHistory.Skip(RecentShortStart).Any(recent => recent.Url == work.Url);
        }

        public bool SetShortReservation(Guid member, long selection, Guid token, ShortWork work, bool excludeRecent = false, ShortWork[] additional = null)
        {
            ShortReservation previous;
            if (work == null)
                return shortReservations.TryGetValue(member, out previous) && previous.Token == token && RemoveShortReservation(member);
            if (mode != RoomMode.ShortVideo || selection != shortVideo.Selection || !CanControl(member) ||
                token == Guid.Empty || work.Url == (shortVideo.Work == null ? null : shortVideo.Work.Url) ||
                excludeRecent && WasRecentlyAdopted(work))
                return false;
            var extras = (additional ?? new ShortWork[0]).Where(candidate => candidate.Url != work.Url &&
                candidate.Url != (shortVideo.Work == null ? null : shortVideo.Work.Url) &&
                !WasRecentlyAdopted(candidate)).GroupBy(candidate => candidate.Url).Select(group => group.First())
                .Take(ShortReservations.AdditionalLimit).ToArray();
            if (shortReservations.TryGetValue(member, out previous) && previous.Token == token &&
                previous.CanUse && previous.Work.Url == work.Url && previous.Additional.Select(candidate => candidate.Url).SequenceEqual(extras.Select(candidate => candidate.Url)))
                return false;
            shortReservations[member] = new ShortReservation(member, token, work, extras);
            shortReservationSnapshot = null;
            return true;
        }

        private bool RemoveShortReservation(Guid member)
        {
            if (!shortReservations.Remove(member))
                return false;
            shortReservationSnapshot = null;
            return true;
        }

        public ShortResult UseShortReservation(Guid member, long selection, Guid token, Guid request, long? revision = null,
            bool excludeRecent = false, Guid requestToken = default(Guid))
        {
            var result = CheckShortRequest(member, selection, request, revision);
            if (result != ShortResult.Applied)
                return result;
            ShortReservation reserved;
            if (!shortReservations.TryGetValue(member, out reserved) || reserved.Token != token || !reserved.CanUse)
                return ShortResult.Unavailable;
            return PublishShortWork(member, selection, reserved.Work, request, revision, excludeRecent, requestToken);
        }

        private void EnterShortVideo(double now)
        {
            savedLongPlayback = Playback.SnapshotAt(now);
            savedLongMode = mode;
            savedCinemaFinished = cinemaFinished;
            shortChangeActor = shortChangeToken = Guid.Empty;
            var work = shortCursor < 0 ? null : shortHistory[shortCursor];
            shortVideo = new ShortVideoState(shortVideo.EndBehavior, Playback.EpisodeRun + 1, work, lastShortLeader);
            var resume = savedShortPlayback;
            StartShortRound(now, resume != null && resume.Playing, resume == null ? 1 : resume.Rate,
                resume == null ? 0 : resume.Position);
            savedShortPlayback = null;
        }

        private void StartShortRound(double now, bool playing, double rate, double position = 0)
        {
            var current = Playback;
            Playback = new PlaybackState(current.Revision + 1, playing, position, now, 1, current.EpisodeRun + 1,
                current.Timeline + 1, false, 1, rate, 0, viewing: current.Viewing);
        }

        private void UpdateShortViewing()
        {
            var current = Playback;
            Playback = current.WithPlayhead(current.PositionAt(PlaybackState.Now), current.Playing);
            RefreshViewing();
        }

        public bool SetShortEndBehavior(ShortEndBehavior behavior)
        {
            if (behavior < ShortEndBehavior.Loop || behavior > ShortEndBehavior.AutoAdvance ||
                behavior == shortVideo.EndBehavior)
                return false;
            if (shortVideo.EndStatus != ShortEndStatus.Idle && behavior == ShortEndBehavior.Loop)
            {
                shortVideo = shortVideo.WithEnd(behavior, ShortEndStatus.Idle);
                StartShortRound(PlaybackState.Now, true, Playback.Rate);
                RefreshViewing();
            }
            else
            {
                shortVideo = shortVideo.WithEnd(behavior, shortVideo.EndStatus, shortVideo.AutomaticRequestId);
                UpdateShortViewing();
            }
            return true;
        }

        public ShortResult MoveShortHistory(Guid id, long selection, bool forward, long revision, Guid token = default(Guid))
        {
            var result = CheckShortRequest(id, selection, Guid.Empty, revision);
            if (result != ShortResult.Applied)
                return result;
            return StepShortHistory(forward, Playback.Playing || shortVideo.EndStatus != ShortEndStatus.Idle, id, token)
                ? ShortResult.Applied : ShortResult.Unavailable;
        }

        private bool StepShortHistory(bool forward, bool playing, Guid actor = default(Guid), Guid token = default(Guid))
        {
            int next = shortCursor + (forward ? 1 : -1);
            if (next < 0 || next >= shortHistory.Count)
                return false;
            shortCursor = next;
            SelectShortWork(shortHistory[next], playing, actor, token);
            return true;
        }

        public ShortResult PublishShortWork(Guid id, long selection, ShortWork work, Guid request, long? revision = null,
            bool excludeRecent = false, Guid token = default(Guid))
        {
            var result = CheckShortRequest(id, selection, request, revision);
            if (result != ShortResult.Applied)
                return result;
            if (shortCursor + 1 < shortHistory.Count)
            {
                // Protocol-13 clients without history only know how to submit a candidate.
                // Advance the room but report that the submitted work itself was superseded.
                if (!revision.HasValue)
                    StepShortHistory(true, Playback.Playing || shortVideo.EndStatus != ShortEndStatus.Idle, request == Guid.Empty ? id : Guid.Empty);
                return ShortResult.Stale;
            }
            if (work == null || shortVideo.Work != null && work.Url == shortVideo.Work.Url ||
                excludeRecent && WasRecentlyAdopted(work))
                return ShortResult.Unavailable;

            if (request == Guid.Empty)
            {
                lastShortLeader = id;
                int previous;
                shortLeadCounts.TryGetValue(id, out previous);
                shortLeadCounts[id] = previous + 1;
            }
            shortHistory.Add(work);
            shortCursor = shortHistory.Count - 1;
            SelectShortWork(work, true, request == Guid.Empty ? id : Guid.Empty, token);
            return ShortResult.Applied;
        }

        private void SelectShortWork(ShortWork work, bool playing, Guid actor, Guid token)
        {
            foreach (var entry in shortReservations.Values.ToArray())
            {
                bool usedPrimary = entry.Work.Url == work.Url;
                var remaining = entry.Additional.Where(candidate => candidate.Url != work.Url).ToArray();
                if (!usedPrimary && remaining.Length == entry.Additional.Length)
                    continue;
                if (usedPrimary && remaining.Length == 0)
                {
                    RemoveShortReservation(entry.Member);
                    continue;
                }
                // Keep advertised lookahead in the very first snapshot for the new selection.
                // A consumed token may still withdraw its previews, but can never select a different work.
                shortReservations[entry.Member] = usedPrimary
                    ? new ShortReservation(entry.Member, entry.Token, remaining[0], remaining.Skip(1).ToArray(), canUse: false)
                    : new ShortReservation(entry.Member, entry.Token, entry.Work, remaining, entry.CanUse);
                shortReservationSnapshot = null;
            }
            shortChangeActor = actor;
            shortChangeToken = token;
            shortVideo = new ShortVideoState(shortVideo.EndBehavior, Playback.EpisodeRun + 1, work, lastShortLeader);
            StartShortRound(PlaybackState.Now, playing, Playback.Rate);
            RefreshViewing();
            RoomLog.Write("SHORT_ROOM_SELECTION selection=" + shortVideo.Selection + " index=" + (shortCursor + 1) +
                " count=" + shortHistory.Count + " playing=" + playing + " url=" + work.Url);
        }

        private ShortResult CheckShortRequest(Guid id, long selection, Guid request, long? revision)
        {
            if (!CanControl(id))
                return ShortResult.Forbidden;
            if (mode != RoomMode.ShortVideo)
                return ShortResult.Unavailable;
            long permissionFloor;
            if (selection != shortVideo.Selection || revision.HasValue &&
                (revision.Value > Playback.Revision ||
                    shortPermissionFloor.TryGetValue(id, out permissionFloor) && revision.Value < permissionFloor))
                return ShortResult.Stale;
            if (request == Guid.Empty)
                return ShortResult.Applied;
            if (request != shortVideo.AutomaticRequestId)
                return ShortResult.Stale;
            return id == shortVideo.LastManualLeaderId ? ShortResult.Applied : ShortResult.Forbidden;
        }

        public ShortResult FailShortAdvance(Guid id, long selection, Guid request, long? revision = null)
        {
            if (request == Guid.Empty)
                return ShortResult.Stale;
            var result = CheckShortRequest(id, selection, request, revision);
            if (result != ShortResult.Applied)
                return result;
            shortVideo = shortVideo.WithEnd(shortVideo.EndBehavior, ShortEndStatus.FeedUnavailable);
            UpdateShortViewing();
            return ShortResult.Applied;
        }

        public bool ReportShortEnd(Guid id, long selection, long episodeRun, long timeline)
        {
            var current = Playback;
            if (mode != RoomMode.ShortVideo || shortVideo.Work == null || !current.Playing ||
                selection != shortVideo.Selection || episodeRun != current.EpisodeRun || timeline != current.Timeline ||
                !IsPresent(id))
                return false;

            if (shortVideo.EndBehavior == ShortEndBehavior.Loop)
                StartShortRound(PlaybackState.Now, true, current.Rate);
            else if (StepShortHistory(true, playing: true))
                return true;
            else
            {
                bool eligible = CanControl(shortVideo.LastManualLeaderId);
                shortVideo = shortVideo.WithEnd(shortVideo.EndBehavior,
                    eligible ? ShortEndStatus.AwaitingWork : ShortEndStatus.LeaderUnavailable,
                    eligible ? Guid.NewGuid() : Guid.Empty);
                Playback = current.WithPlayhead(current.PositionAt(PlaybackState.Now), false);
            }
            RefreshViewing();
            return true;
        }

        private void FenceShortPermission(Guid id)
        {
            if (mode != RoomMode.ShortVideo)
                return;
            UpdateShortViewing();
            shortPermissionFloor[id] = Playback.Revision;
        }

        private void InvalidateShortLeader(Guid id)
        {
            RemoveShortReservation(id);
            if (shortVideo.EndStatus != ShortEndStatus.AwaitingWork || shortVideo.LastManualLeaderId != id)
                return;
            shortVideo = shortVideo.WithEnd(shortVideo.EndBehavior, ShortEndStatus.LeaderUnavailable);
            UpdateShortViewing();
        }
    }
}
