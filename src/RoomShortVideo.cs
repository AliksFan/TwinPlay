using System;
using System.Collections.Generic;
using System.Linq;

namespace TwinPlay
{
    internal sealed partial class Room
    {
        private ShortVideoState shortVideo;
        private readonly Dictionary<Guid, ShortReservation> shortReservations = new Dictionary<Guid, ShortReservation>();
        private ShortReservations shortReservationSnapshot;
        private PlaybackState savedLongPlayback;
        private RoomMode savedLongMode;
        private bool savedCinemaFinished;

        public ShortReservations GetShortReservations()
        {
            long selection = mode == RoomMode.ShortVideo ? shortVideo.Selection : 0;
            if (shortReservationSnapshot == null || shortReservationSnapshot.Selection != selection)
                shortReservationSnapshot = new ShortReservations(selection, shortReservations.Values.ToArray());
            return shortReservationSnapshot;
        }

        public bool SetShortReservation(Guid member, long selection, Guid token, ShortWork work)
        {
            ShortReservation previous;
            if (work == null)
                return shortReservations.TryGetValue(member, out previous) && previous.Token == token && RemoveShortReservation(member);
            if (mode != RoomMode.ShortVideo || selection != shortVideo.Selection || !CanControl(member) ||
                token == Guid.Empty || work.Url == (shortVideo.Work == null ? null : shortVideo.Work.Url))
                return false;
            if (shortReservations.TryGetValue(member, out previous) && previous.Token == token)
                return false;
            shortReservations[member] = new ShortReservation(member, token, work);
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

        public ShortResult UseShortReservation(Guid member, long selection, Guid token, Guid request)
        {
            var result = CheckShortRequest(member, selection, request);
            if (result != ShortResult.Applied)
                return result;
            ShortReservation reserved;
            if (!shortReservations.TryGetValue(member, out reserved) || reserved.Token != token)
                return ShortResult.Unavailable;
            return PublishShortWork(member, selection, reserved.Work, request);
        }

        private void EnterShortVideo(double now)
        {
            savedLongPlayback = Playback.SnapshotAt(now);
            savedLongMode = mode;
            savedCinemaFinished = cinemaFinished;
            shortVideo = new ShortVideoState(shortVideo.EndBehavior, Playback.EpisodeRun + 1);
            StartShortRound(now, false, 1);
        }

        private void StartShortRound(double now, bool playing, double rate)
        {
            var current = Playback;
            Playback = new PlaybackState(current.Revision + 1, playing, 0, now, 1, current.EpisodeRun + 1,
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

        public ShortResult PublishShortWork(Guid id, long selection, ShortWork work, Guid request)
        {
            var result = CheckShortRequest(id, selection, request);
            if (result != ShortResult.Applied)
                return result;
            if (work == null)
                return ShortResult.Unavailable;

            var leader = request == Guid.Empty ? id : shortVideo.LastManualLeaderId;
            RemoveShortReservation(id);
            foreach (var other in shortReservations.Values.Where(entry => entry.Work.Url == work.Url).ToArray())
                RemoveShortReservation(other.Member);
            shortVideo = new ShortVideoState(shortVideo.EndBehavior, Playback.EpisodeRun + 1, work, leader);
            StartShortRound(PlaybackState.Now, true, Playback.Rate);
            RefreshViewing();
            return ShortResult.Applied;
        }

        private ShortResult CheckShortRequest(Guid id, long selection, Guid request)
        {
            if (!CanControl(id))
                return ShortResult.Forbidden;
            if (mode != RoomMode.ShortVideo)
                return ShortResult.Unavailable;
            if (selection != shortVideo.Selection)
                return ShortResult.Stale;
            if (request == Guid.Empty)
                return ShortResult.Applied;
            if (request != shortVideo.AutomaticRequestId)
                return ShortResult.Stale;
            return id == shortVideo.LastManualLeaderId ? ShortResult.Applied : ShortResult.Forbidden;
        }

        public ShortResult FailShortAdvance(Guid id, long selection, Guid request)
        {
            if (request == Guid.Empty)
                return ShortResult.Stale;
            var result = CheckShortRequest(id, selection, request);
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
