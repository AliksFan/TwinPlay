using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private ShortReservations roomShortReservations;
        private ShortPick ownShortPick;
        private ShortPickRead shortPickRead;
        private long shortPickGeneration;
        private long backgroundPickSelection;

        private sealed class ShortPick
        {
            public readonly ShortWork Work;
            public readonly ShortSource Source;
            public readonly long Generation;
            public readonly Guid Token = Guid.NewGuid();
            public readonly string Message;
            public long AnnouncedSelection;

            public ShortPick(long generation, ShortSource source, ShortWork work, string message = null)
            {
                Generation = generation;
                Source = source;
                Work = work;
                Message = message;
            }
        }

        private sealed class ShortPickRead
        {
            public readonly CancellationTokenSource Lifetime = new CancellationTokenSource();
            public readonly long Selection;
            public Task<ShortPick> Result;

            public ShortPickRead(long selection) { Selection = selection; }
        }

        private Guid ShortSelf { get { return host != null ? id : guest == null ? Guid.Empty : guest.Id; } }

        private void ApplyShortReservationPlayback()
        {
            var active = ActiveShort;
            if (active == null)
            {
                ResetShortReservations();
                return;
            }
            if (shortFlight != null && shortFlight.SendToken != Guid.Empty && shortFlight.Selection != active.Selection &&
                shortFlight.Pick != null && active.LastManualLeaderId == ShortSelf && active.Work != null &&
                active.Work.Url == shortFlight.Pick.Work.Url)
                CommitShortPick(shortFlight);

            if (shortPickRead != null && shortPickRead.Selection != active.Selection)
                shortPickRead.Lifetime.Cancel();
            if (ownShortPick != null && active.Work != null && ownShortPick.Work.Url == active.Work.Url)
                ownShortPick = null;
            SyncShortPreloads();
            ConsiderAutomaticShort();
            ConsiderShortReservation();
        }

        private void ReceiveShortReservations(ShortReservations snapshot)
        {
            if (guestReconnecting || snapshot.Selection != (ActiveShort == null ? 0 : ActiveShort.Selection))
                return;
            roomShortReservations = snapshot;
            SyncShortPreloads();
            ConsiderShortReservation();
        }

        private void SyncShortPreloads()
        {
            var active = ActiveShort;
            var entries = active == null || guestReconnecting || roomShortReservations == null ?
                Enumerable.Empty<ShortReservation>() : roomShortReservations.Entries;
            player.SetShortPreloadWorks(entries.Where(entry => entry.Member != ShortSelf ||
                ownShortPick != null && entry.Token == ownShortPick.Token).Select(entry => entry.Work));
        }

        private bool IsAnnouncedShortPick(ShortPick pick, long selection)
        {
            return roomShortReservations != null && roomShortReservations.Selection == selection &&
                roomShortReservations.Entries.Any(entry => entry.Member == ShortSelf && entry.Token == pick.Token);
        }

        private void PublishShortReservation(long selection, Guid token, ShortWork work)
        {
            if (host != null)
                host.ReserveShortWork(selection, token, work);
            else if (guest != null && !guestReconnecting)
                guest.ReserveShortWork(selection, token, work);
        }

        private async void ConsiderShortReservation()
        {
            var active = ActiveShort;
            if (!CanLeadShort || shortFlight != null || !player.CanBeginShortPreload ||
                guest != null && (roomShortReservations == null || roomShortReservations.Selection != active.Selection))
                return;
            long selection = active.Selection;
            if (ownShortPick == null)
            {
                if (backgroundPickSelection == selection || shortSources.Rotation().Length == 0)
                    return;
                backgroundPickSelection = selection;
                var pick = await FindShortPick(false);
                if (!CanLeadShort || ActiveShort.Selection != selection || pick == null || pick.Work == null ||
                    pick.Generation != shortPickGeneration || shortFlight != null)
                    return;
                ownShortPick = pick;
            }
            var own = ownShortPick;
            if (own.AnnouncedSelection == selection || IsAnnouncedShortPick(own, selection))
                return;
            own.AnnouncedSelection = selection;
            RoomLog.Write("SHORT_RESERVED selection=" + selection + " token=" + own.Token + " source=" + own.Source + " url=" + own.Work.Url);
            PublishShortReservation(selection, own.Token, own.Work);
        }

        private async Task<ShortPick> FindShortPick(bool manualOrAutomatic)
        {
            long selection = ActiveShort.Selection;
            long generation = shortPickGeneration;
            while (shortPickRead != null)
            {
                var pending = shortPickRead;
                bool shared = pending.Selection == selection && !pending.Lifetime.IsCancellationRequested;
                var result = await pending.Result;
                if (shared || !CanLeadShort || ActiveShort.Selection != selection || generation != shortPickGeneration)
                    return shared ? result : null;
                if (shortPickRead == pending)
                    await Task.Yield();
            }
            var read = shortPickRead = new ShortPickRead(selection);
            read.Result = ReadShortPick(generation, ActiveShort.Work, read.Lifetime.Token);
            try { return await read.Result; }
            finally
            {
                shortPickRead = null;
                read.Lifetime.Dispose();
                if (!manualOrAutomatic && read.Selection != (ActiveShort == null ? 0 : ActiveShort.Selection))
                    ConsiderShortReservation();
            }
        }

        private async Task<ShortPick> ReadShortPick(long generation, ShortWork current, CancellationToken cancellation)
        {
            var failures = new List<string>();
            try
            {
                foreach (var source in shortSources.Rotation())
                {
                    cancellation.ThrowIfCancellationRequested();
                    var attempt = await ReadShortSource(source, current, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    if (attempt.Work != null && (current == null || attempt.Work.Url != current.Url) && shortSources.Contains(source))
                        return new ShortPick(generation, source, attempt.Work);
                    if (!string.IsNullOrEmpty(attempt.Message) && !failures.Contains(attempt.Message))
                        failures.Add(attempt.Message);
                }
            }
            catch (OperationCanceledException) { return null; }
            return new ShortPick(generation, default(ShortSource), null,
                failures.Count == 0 ? "没有可用的短视频来源。" : string.Join(" ", failures));
        }

        private void CommitShortPick(ShortFlight flight)
        {
            var pick = flight.Pick;
            if (pick == null || flight.Accepted)
                return;
            flight.Accepted = true;
            if (ownShortPick == pick)
                ownShortPick = null;
            if (pick.Generation == shortPickGeneration)
            {
                if (pick.Source == ShortSource.BilibiliRecommended)
                    biliFeed.Commit(pick.Work.ToBilibiliSource());
                else
                {
                    var channel = ToDouyinChannel(pick.Source);
                    DouyinFeed feed;
                    if (douyinFeeds.TryGetValue(channel, out feed))
                        feed.Commit(channel, pick.Work.DouyinId);
                }
            }
            if (!shortSources.AdvanceAfter(pick.Source))
                ShowFeedback("已切换短视频，来源轮换位置无法保存。", true);
        }

        private void WithdrawShortPick()
        {
            shortPickGeneration++;
            backgroundPickSelection = 0;
            if (shortPickRead != null)
                shortPickRead.Lifetime.Cancel();
            var old = ownShortPick;
            ownShortPick = null;
            if (old != null && old.AnnouncedSelection != 0)
                PublishShortReservation(old.AnnouncedSelection, old.Token, null);
            SyncShortPreloads();
        }

        private void InvalidateShortMedia(ShortPlatform platform)
        {
            WithdrawShortPick();
            player.InvalidateShortPreloadPlatform(platform);
            ConsiderShortReservation();
        }

        private void ResetShortReservations()
        {
            roomShortReservations = null;
            WithdrawShortPick();
        }
    }
}
