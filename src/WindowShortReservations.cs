using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using ShortPick = TwinPlay.ShortChannelRotation.Candidate;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private ShortReservations roomShortReservations;
        private TaskCompletionSource<bool> shortReservationsUpdated = NewShortSignal();
        private static readonly ShortWork[] NoRecentShortWorks = new ShortWork[0];

        private bool AwaitingShortRecent
        {
            get
            {
                return (solo != null || host != null || guest != null && guest.SupportsShortRecent) &&
                    (roomShortReservations == null || roomShortReservations.Selection != ActiveShort.Selection ||
                        roomShortReservations.Recent == null);
            }
        }

        private bool AtEarliestShort
        {
            get
            {
                var active = ActiveShort;
                return active != null && active.Work != null && roomShortReservations != null &&
                    roomShortReservations.Selection == active.Selection && roomShortReservations.CanGoBack == false;
            }
        }

        private ShortWork[] RecentShortWorks
        {
            get { return roomShortReservations == null ? NoRecentShortWorks : roomShortReservations.Recent ?? NoRecentShortWorks; }
        }
        private ShortPick ownShortPick;
        private long ownShortAnnouncement;
        private string[] ownShortAdditional = new string[0];
        private long shortAcceptedSelection;
        private ShortChannelRotation shortRotation;

        private Guid ShortSelf { get { return solo != null || host != null ? id : guest == null ? Guid.Empty : guest.Id; } }

        private void ApplyShortReservationPlayback()
        {
            var active = ActiveShort;
            UpdateShortLeader();
            if (active == null)
            {
                if (!startupShortAllowed || startupShortFinished || solo == null)
                    ResetShortReservations();
                return;
            }
            if (solo != null)
                ReceiveShortReservations(solo.GetShortReservations());
            else
                SyncShortPreloads();
            ScheduleShortInputs();
            ConsiderAutomaticShort();
            ConsiderShortReservation();
        }

        private void ReceiveShortReservations(ShortReservations snapshot)
        {
            if (guestReconnecting || snapshot.Selection != (ActiveShort == null ? 0 : ActiveShort.Selection))
                return;
            FenceShortInputs(snapshot);
            roomShortReservations = snapshot;
            var updated = shortReservationsUpdated;
            shortReservationsUpdated = NewShortSignal();
            updated.TrySetResult(true);
            ScheduleShortInputs();
            UpdateShortControls();
            SyncShortPreloads();
            ConsiderAutomaticShort();
            ConsiderShortReservation();
        }

        private void PrepareShortPresentation(RoomViewingState state, bool joining)
        {
            var previous = ActiveShort;
            var selected = state != null && state.Mode == RoomMode.ShortVideo ? state.Short : null;
            if (selected == null || selected.Work == null)
                return;

            if (previous != null && previous.Selection != selected.Selection && !joining)
            {
                var snapshot = roomShortReservations;
                bool back = snapshot != null && snapshot.Selection == previous.Selection &&
                    snapshot.Backward.Length != 0 && snapshot.Backward[0].Url == selected.Work.Url;
                if (shortNavigation != Guid.Empty && shortNavigationSelection == previous.Selection &&
                    (snapshot == null || !snapshot.HasLookahead))
                    back = !shortNavigationForward;
                player.SetShortPresentationDirection(selected.Selection, !back);
                player.SetShortPresentationPreview(true, null);
                player.SetShortPresentationPreview(false, null);
            }
            if (solo != null && startupShortPick != null)
                EndStartupShortPreload(preservePage: selected.Work.Url == startupShortPick.Work.Url &&
                    IsShortSourceEnabled(startupShortPick.Source) && !startupShortPick.Invalidated);
            else
                EndStartupShortPreload();
            var work = selected.Work;
            if (work.Title == null && work.CoverUrl == null)
            {
                var submitting = shortFlight == null || shortFlight.Pick == null ? null : shortFlight.Pick.Work;
                work = submitting != null && submitting.Url == work.Url ? submitting :
                    shortRotation.LocalWorks().FirstOrDefault(candidate => candidate.Url == work.Url) ?? work;
            }
            OfferShortArtwork(work);
        }

        private void OfferShortArtwork(ShortWork work)
        {
            if (work != null && (work.Title != null || work.CoverUrl != null))
                player.SetShortPresentationMetadata(work, work.Title, work.CoverUrl);
        }

        private void SyncShortPreloads()
        {
            var active = ActiveShort;
            if (active == null || guestReconnecting || !webViewRuntime.State.CanUseWebView)
            {
                player.SetShortPresentationPreview(true, null);
                player.SetShortPresentationPreview(false, null);
                player.SetShortPreloadWorks(NoRecentShortWorks);
                return;
            }
            var snapshot = roomShortReservations;
            if (snapshot == null || snapshot.Selection != active.Selection)
                return;
            var recent = RecentShortWorks;
            var own = shortRotation.LocalWorks(IsShortSourceEnabled).ToDictionary(work => work.Url);
            IEnumerable<ShortWork> plan = snapshot.PreloadOrder(active.Work, (entry, work) => entry.Member != ShortSelf ||
                CanLeadShort && (snapshot.HasLookahead ? own.ContainsKey(work.Url) :
                    ownShortPick != null && entry.Token == ownShortPick.Token && own.ContainsKey(work.Url)));
            if (!snapshot.HasLookahead)
                plan = plan.Where(work => !recent.Any(previous => previous.Url == work.Url));
            var works = plan.Select(work => own.ContainsKey(work.Url) ? own[work.Url] : work).ToArray();
            if (solo != null && active.Work == null)
                works = startupShortPick == null ? works.Take(1).ToArray() : NoRecentShortWorks;
            if (snapshot.HasLookahead)
                player.SetShortRetainedWorks(snapshot.Backward);
            player.SetShortPreloadWorks(works);
            var next = snapshot.Forward.FirstOrDefault();
            if (next == null && CanLeadShort && (snapshot.HasLookahead || guest == null || !guest.SupportsShortHistory))
            {
                ShortSource[] skipped;
                var pick = shortRotation.Choose(AvailableShortSources(), active.Work, out skipped, recent);
                next = pick == null ? null : pick.Work;
            }
            var priorWork = snapshot.Backward.FirstOrDefault();
            OfferShortArtwork(next);
            OfferShortArtwork(priorWork);
            player.SetShortPresentationPreview(true, next);
            player.SetShortPresentationPreview(false, priorWork);
            RoomLog.Write("SHORT_PRELOAD_PLAN selection=" + active.Selection + " controllers=" +
                (snapshot.Controllers == null ? "legacy" : snapshot.Controllers.Length.ToString()) +
                " urls=" + string.Join(",", works.Select(work => work.Url)));

        }

        private bool IsAnnouncedShortPick(ShortPick pick, long selection)
        {
            return roomShortReservations != null && roomShortReservations.Selection == selection &&
                roomShortReservations.Entries.Any(entry => entry.Member == ShortSelf && entry.Token == pick.Token &&
                    entry.Work.Url == pick.Work.Url);
        }

        private bool PublishShortReservation(long selection, Guid token, ShortWork work, ShortWork[] additional = null)
        {
            if (solo != null)
            {
                if (!solo.SetShortReservation(id, selection, token, work, excludeRecent: true, additional: additional))
                    return false;
                ReceiveShortReservations(solo.GetShortReservations());
                return true;
            }
            if (host != null)
            {
                host.ReserveShortWork(selection, token, work, excludeRecent: true, additional: additional);
                return true;
            }
            return guest != null && !guestReconnecting && guest.ReserveShortWork(selection, token, work, additional);
        }

        private void ConsiderShortReservation()
        {
            if (!CanLeadShort || shortFlight != null || ShortAcceptancePending || AwaitingShortRecent ||
                !webViewRuntime.State.CanUseWebView ||
                solo != null && player.ShortMemoryPressure)
                return;
            var active = ActiveShort;
            var ordered = AvailableShortSources();
            var recent = RecentShortWorks;
            shortRotation.Prepare(ordered, active.Selection, active.Work, retryFailures: false, recent: recent);
            if (SupportsShortLookahead && (active.Work == null ? solo == null : player.CanBeginShortPreload))
                shortRotation.PrepareLookahead(ordered, active.Selection, active.Work, recent, ShortReservations.AdditionalLimit + 1);
            if (solo == null && guest != null && (roomShortReservations == null || roomShortReservations.Selection != active.Selection))
                return;
            RefreshShortAnnouncement(active, ordered, recent);
        }

        private bool SupportsShortLookahead
        {
            get { return solo != null || host != null || guest != null && guest.SupportsShortLookahead; }
        }

        private void RefreshShortAnnouncement(ShortVideoState active, ShortSource[] ordered, ShortWork[] recent)
        {
            ShortSource[] skipped;
            var pick = ChooseShortPick(ordered, active.Work, out skipped, recent);
            if (pick == null)
            {
                ClearShortAnnouncement();
                return;
            }
            if (ownShortPick != pick)
            {
                // A replacement reservation supersedes the old token in one room update.
                ownShortPick = pick;
                ownShortAnnouncement = 0;
            }
            var additional = SupportsShortLookahead ? shortRotation.Alternatives(ordered, pick, active.Work, recent)
                .Select(candidate => candidate.Work).Where(work => work.Url != pick.Work.Url)
                .GroupBy(work => work.Url).Select(group => group.First()).Take(ShortReservations.AdditionalLimit).ToArray()
                : NoRecentShortWorks;
            var urls = additional.Select(work => work.Url).ToArray();
            if (ownShortAnnouncement == active.Selection && ownShortAdditional.SequenceEqual(urls))
                return;
            // Record the announcement before the synchronous solo snapshot callback.
            long previousAnnouncement = ownShortAnnouncement;
            var previousAdditional = ownShortAdditional;
            ownShortAnnouncement = active.Selection;
            ownShortAdditional = urls;
            if (PublishShortReservation(active.Selection, pick.Token, pick.Work, additional))
            {
                RoomLog.Write("SHORT_RESERVED selection=" + active.Selection + " token=" + pick.Token +
                    " source=" + pick.Source + " url=" + pick.Work.Url + " following=" + additional.Length);
            }
            else
            {
                ownShortAnnouncement = previousAnnouncement;
                ownShortAdditional = previousAdditional;
            }
        }

        private async Task<ShortPick> FindShortPick(ShortFlight flight)
        {
            bool retryFailures = true;
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (flight.Cancellation.Token.Register(() => cancelled.TrySetResult(true)))
            {
                var snapshotBudget = Task.Delay(TimeSpan.FromSeconds(3), flight.Cancellation.Token);
                while (IsCurrentFlight(flight) && AwaitingShortRecent && !snapshotBudget.IsCompleted)
                    await Task.WhenAny(shortReservationsUpdated.Task, cancelled.Task, snapshotBudget);
                var pickBudget = Task.Delay(TimeSpan.FromSeconds(50), flight.Cancellation.Token);
                while (IsCurrentFlight(flight) && !AwaitingShortRecent && !pickBudget.IsCompleted)
                {
                    var ordered = AvailableShortSources();
                    var recent = RecentShortWorks;
                    shortRotation.Prepare(ordered, flight.Selection, ActiveShort.Work, retryFailures, recent);
                    retryFailures = false;
                    ShortSource[] skipped;
                    var pick = ChooseShortPick(ordered, ActiveShort.Work, out skipped, recent);
                    if (pick != null)
                    {
                        flight.Skipped = skipped;
                        return pick;
                    }
                    var pending = shortRotation.Pending(ordered).ToArray();
                    if (pending.Length == 0)
                        break;
                    await Task.WhenAny(pending.Concat(new[] { cancelled.Task, flight.SourcesChanged.Task, pickBudget }));
                }
            }
            return null;
        }

        private void CommitShortPick(ShortFlight flight)
        {
            var pick = flight.Pick;
            if (pick == null)
                return;
            // Keep the reservation and its WebView attached until the playback update takes it.
            shortAcceptedSelection = flight.Selection;
            if (!shortRotation.Accept(pick, flight.Skipped.Where(shortSources.Contains)))
                return;
            RoomLog.Write("SHORT_PICK_ACCEPTED selection=" + flight.Selection + " source=" + pick.Source + " url=" + pick.Work.Url);
            if (pick.Source == ShortSource.BilibiliRecommended)
                biliFeed.Commit(pick.Work.ToBilibiliSource());
            else
            {
                var channel = ToDouyinChannel(pick.Source);
                DouyinFeed feed;
                if (douyinFeeds.TryGetValue(channel, out feed))
                    feed.Commit(channel, pick.Work.DouyinId);
            }
            if (!shortSources.AdvanceAfter(pick.Source))
                ShowFeedback("已切换短视频，来源轮换位置无法保存。", true);
        }

        private void ClearShortAnnouncement()
        {
            var old = ownShortPick;
            long selection = ownShortAnnouncement;
            ownShortPick = null;
            ownShortAnnouncement = 0;
            ownShortAdditional = new string[0];
            if (old != null && selection != 0)
                PublishShortReservation(selection, old.Token, null);
            SyncShortPreloads();
        }

        private void RefreshShortAnnouncementAfterSourceChange()
        {
            if (CanLeadShort && !AwaitingShortRecent)
                RefreshShortAnnouncement(ActiveShort, AvailableShortSources(), RecentShortWorks);
            else
                ClearShortAnnouncement();
            SyncShortPreloads();
        }

        // The source settings panel calls this after updating the stored selection.
        private void WithdrawShortPick()
        {
            shortRotation.Invalidate(source => !IsShortSourceEnabled(source) || !CanLeadShort &&
                (!startupShortAllowed || startupShortFinished), forgetMisses: true);
            ConsiderStartupShortPreload();
            RefreshShortAnnouncementAfterSourceChange();
            UpdateShortControls();
        }

        private void ResetShortReservations()
        {
            CancelShortInputs();
            roomShortReservations = null;
            shortAcceptedSelection = 0;
            shortRotation.Invalidate(source => true, forgetMisses: true);
            ClearShortAnnouncement();
        }
    }
}
