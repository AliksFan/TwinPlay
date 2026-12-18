using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace TwinPlay
{
    internal static class ShortChannelRotationProbe
    {
        private const ShortSource Bili = ShortSource.BilibiliRecommended;
        private const ShortSource Follow = ShortSource.DouyinFollowing;
        private const ShortSource Featured = ShortSource.DouyinFeatured;
        private static readonly ShortSource[] Sources = { Bili, Follow, Featured };

        private sealed class Read
        {
            public readonly TaskCompletionSource<ShortAttempt> Result = new TaskCompletionSource<ShortAttempt>();
            public CancellationToken Token;
            public ShortWork Current;
            public bool Refresh;
        }

        private sealed class Fixture
        {
            public readonly ShortChannelRotation Rotation;
            public readonly Dictionary<ShortSource, List<Read>> Reads = new Dictionary<ShortSource, List<Read>>();

            public Fixture()
            {
                foreach (var source in Sources)
                    Reads.Add(source, new List<Read>());
                Rotation = new ShortChannelRotation((source, current, recent, refresh, token) =>
                {
                    var read = new Read { Token = token, Current = current, Refresh = refresh };
                    Reads[source].Add(read);
                    return read.Result.Task;
                });
            }

            public void Prepare(long selection = 1, ShortWork current = null, bool retry = false)
            {
                Rotation.Prepare(Sources, selection, current, retry);
                Pump();
            }

            public void Complete(ShortSource source, ShortWork work, ShortFeedMiss miss = ShortFeedMiss.Unavailable)
            {
                Reads[source].Last().Result.SetResult(new ShortAttempt(work, miss));
                Pump();
            }

            public ShortChannelRotation.Candidate Choose(ShortWork current, out ShortSource[] skipped)
            {
                return Rotation.Choose(Rotation.Order(Sources), current, out skipped);
            }
        }

        [STAThread]
        public static int Main()
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                FastThenMissed();
                InvalidatedAndFailed();
                RecentCandidates();
                RoomAuthority();
                LookaheadWireAndHandoff();
                RetainLookaheadAcrossSelections();
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void FastThenMissed()
        {
            var owner = new Fixture();
            var other = new Fixture();
            var fast = ShortWork.Douyin("7714327072948194560");
            var slow = ShortWork.Bilibili("BV1Kb411W75N", 2);
            var following = ShortWork.Douyin("7712737964660477224");
            owner.Prepare();
            owner.Prepare(retry: true);
            other.Prepare();
            Require(owner.Reads.Values.All(reads => reads.Count == 1), "one parallel read per channel");
            owner.Complete(Featured, fast);
            ShortSource[] skipped;
            var first = owner.Choose(null, out skipped);
            Require(first.Work == fast && skipped.SequenceEqual(new[] { Bili, Follow }), "first ready wins without waiting");
            Require(owner.Rotation.Order(new[] { Featured, Follow, Bili }).First() == Featured,
                "choosing does not move the rotation");
            owner.Complete(Bili, slow);
            owner.Complete(Follow, following);
            Require(first.Work == fast, "late arrivals do not change an already chosen candidate");
            Require(owner.Rotation.Accept(first, skipped), "accepted work is consumed");
            Require(!owner.Rotation.Accept(first, skipped), "the same acceptance cannot consume twice");
            Require(other.Rotation.Order(new[] { Featured, Bili, Follow }).First() == Featured,
                "another owner's order remains independent");
            owner.Prepare(2, fast);
            Require(owner.Reads[Bili].Count == 1 && owner.Reads[Follow].Count == 1 && owner.Reads[Featured].Count == 2,
                "other channel results carry across room selections");
            Require(owner.Rotation.Order(new[] { Featured, Follow, Bili }).SequenceEqual(new[] { Bili, Follow, Featured }),
                "missed channels lead the next turn in rotation order");
            var next = owner.Choose(fast, out skipped);
            Require(next.Work == slow && skipped.Length == 0, "simultaneously ready channels follow priority and rotation");
            owner.Rotation.Accept(next, skipped);
            Require(owner.Choose(slow, out skipped).Work == following, "the next outstanding miss is still retained");
            Console.WriteLine("PASS parallel reads, fallback, no pre-acceptance advancement, late readiness, and independent owners");
        }

        private static void InvalidatedAndFailed()
        {
            var fixture = new Fixture();
            var work = ShortWork.Douyin("7714327072948194560");
            fixture.Prepare();
            fixture.Rotation.Invalidate(source => source == Bili, forgetMisses: true);
            fixture.Prepare();
            Require(fixture.Reads[Bili].Single().Token.IsCancellationRequested,
                "an invalidated browser drains before starting another read");
            fixture.Complete(Bili, ShortWork.Bilibili("BV1Kb411W75N", 2));
            fixture.Complete(Follow, work);
            fixture.Complete(Featured, null);
            fixture.Prepare(2, work);
            Require(fixture.Reads[Bili].Count == 2 && fixture.Reads[Follow].Count == 2 &&
                fixture.Reads[Follow].Last().Current == work, "late profile result and current duplicate are replaced");
            fixture.Complete(Bili, null);
            fixture.Complete(Follow, work);
            fixture.Complete(Featured, null);
            ShortSource[] skipped;
            Require(fixture.Choose(work, out skipped) == null && !fixture.Rotation.Pending(Sources).Any() &&
                fixture.Rotation.Failures(Sources).SequenceEqual(new[] { ShortFeedMiss.Unavailable, ShortFeedMiss.Empty }),
                "all failures are terminal, equal diagnostics are deduplicated, and duplicates report why");
            fixture.Prepare(2, work);
            Require(fixture.Reads.Values.All(reads => reads.Count == 2), "background does not repeatedly retry failures");
            fixture.Prepare(2, work, retry: true);
            Require(fixture.Reads.Values.All(reads => reads.Count == 3 && reads.Last().Refresh),
                "explicit retry fetches each failed channel once with a fresh page");
            fixture.Rotation.Invalidate(source => true, forgetMisses: true);
            Require(fixture.Reads.Values.All(reads => reads.Last().Token.IsCancellationRequested),
                "room reset cancels all slots");
            Console.WriteLine("PASS account/channel invalidation, cancel drain, duplicates, all failures, and retry");
        }

        private static void RecentCandidates()
        {
            var fixture = new Fixture();
            var recentBili = ShortWork.Bilibili("BV1Kb411W75N", 2);
            var recentDouyin = ShortWork.Douyin("7712737964660477224");
            var current = ShortWork.Bangumi(29096);
            var next = ShortWork.Bilibili("BV1Kb411W75N", 3);
            var recent = new[] { recentBili, recentDouyin, current };
            fixture.Prepare();
            fixture.Complete(Bili, recentBili);
            fixture.Complete(Featured, recentDouyin);
            ShortSource[] skipped;
            Require(fixture.Rotation.Choose(Sources, current, out skipped, recent) == null,
                "a candidate carried from an earlier selection is rechecked against the room");
            fixture.Rotation.Prepare(Sources, 2, current, false, recent);
            Pump();
            fixture.Complete(Bili, next);
            fixture.Complete(Featured, recentDouyin);
            fixture.Complete(Follow, recentDouyin);
            Require(fixture.Rotation.Choose(Sources, current, out skipped, recent).Work == next,
                "a different part is eligible and a faulty adapter cannot resubmit a blocked work");
            fixture.Rotation.Prepare(Sources, 2, current, false, recent);
            Pump();
            Require(fixture.Reads[Featured].Count == 2,
                "silent preload does not restart a channel that ran out of new candidates");
            Console.WriteLine("PASS cached and late candidates respect the last three works without consuming skipped entries");
        }

        private static void RoomAuthority()
        {
            var owner = Guid.NewGuid();
            var guest = Guid.NewGuid();
            var follower = Guid.NewGuid();
            var playlist = EpisodePlaylist.FromSources(new EpisodeSource[0]);
            var room = new Room(owner, "QA owner", playlist, settings: new RoomSettings(RoomMode.ShortVideo, false));
            Require(room.Join(guest, "QA guest", playlist) && room.Join(follower, "QA follower", playlist), "room joins");
            Require(room.SetPlaybackPermission(guest, true), "room grants lead permission");
            var selection = room.Playback.Viewing.Short.Selection;
            var work = ShortWork.Douyin("7714327072948194560");
            var next = ShortWork.Bilibili("BV1Kb411W75N", 2);
            var ownerToken = Guid.NewGuid();
            var replacementToken = Guid.NewGuid();
            Require(room.SetShortReservation(owner, selection, ownerToken, next) &&
                room.SetShortReservation(owner, selection, replacementToken, work) &&
                room.SetShortReservation(guest, selection, Guid.NewGuid(), work) &&
                !room.SetShortReservation(follower, selection, Guid.NewGuid(), next), "one reservation per eligible owner");
            Require(room.GetShortReservations().Entries.Length == 2 &&
                room.UseShortReservation(owner, selection, ownerToken, Guid.Empty) == ShortResult.Unavailable,
                "a stale reservation token cannot consume the replacement");
            Require(room.UseShortReservation(owner, selection, replacementToken, Guid.Empty) == ShortResult.Applied &&
                room.GetShortReservations().Entries.Length == 0, "one acceptance removes reservations for the same work");
            var current = room.Playback;
            var nextSelection = current.Viewing.Short.Selection;
            Require(room.PublishShortWork(guest, nextSelection, work, Guid.Empty) == ShortResult.Unavailable &&
                room.Playback.Viewing.Short.Selection == nextSelection, "direct publication cannot restart the current work");
            Require(room.SetShortEndBehavior(ShortEndBehavior.AutoAdvance), "auto advance configured");
            current = room.Playback;
            Require(room.ReportShortEnd(follower, nextSelection, current.EpisodeRun, current.Timeline), "follower reports an end");
            Guid request = room.Playback.Viewing.Short.AutomaticRequestId;
            Require(room.PublishShortWork(guest, nextSelection, next, request) == ShortResult.Forbidden,
                "automatic request is bound to last manual leader");
            Require(room.PublishShortWork(guest, nextSelection, next, Guid.Empty) == ShortResult.Applied &&
                room.PublishShortWork(owner, nextSelection, work, request) == ShortResult.Stale,
                "manual and automatic contenders can only switch once");
            current = room.Playback;
            Require(current.Viewing.Short.LastManualLeaderId == guest &&
                room.ReportShortEnd(guest, current.Viewing.Short.Selection, current.EpisodeRun, current.Timeline),
                "guest takes over and opens a subsequent automatic round");
            request = room.Playback.Viewing.Short.AutomaticRequestId;
            Require(room.SetShortReservation(guest, current.Viewing.Short.Selection, Guid.NewGuid(), work) &&
                room.SetPlaybackPermission(guest, false) && room.GetShortReservations().Entries.Length == 0 &&
                room.PublishShortWork(guest, current.Viewing.Short.Selection, work, request) == ShortResult.Forbidden,
                "revocation expires reservation and auto request");
            Require(room.SetPlaybackPermission(guest, true) &&
                room.SetShortReservation(guest, current.Viewing.Short.Selection, Guid.NewGuid(), work),
                "guest can prepare after regrant");
            room.SetReconnecting(guest, true);
            Require(room.GetShortReservations().Entries.Length == 0, "reconnecting expires the previous reservation");
            Console.WriteLine("PASS same-work deduplication, reservation tokens, manual/automatic race, revocation, and reconnect");
        }

        private static void LookaheadWireAndHandoff()
        {
            var owner = Guid.NewGuid();
            var playlist = EpisodePlaylist.FromSources(new EpisodeSource[0]);
            var room = new Room(owner, "QA owner", playlist, settings: new RoomSettings(RoomMode.ShortVideo, false));
            var members = Enumerable.Range(0, 6).Select(index => index == 0 ? owner : Guid.NewGuid()).ToArray();
            var head = ShortWork.Douyin("7500000000000000011").WithMetadata("Fixture", "https://p1.douyinpic.com/cover.jpg");
            int[] expected = { 3, 4, 5, 5, 5, 5 };
            var selection = room.Playback.Viewing.Short.Selection;
            for (int index = 0; index < members.Length; index++)
            {
                var member = members[index];
                var work = index == 0 ? head : ShortWork.Douyin((7500000000000000011L + index * 3L).ToString());
                var extras = new[] { ShortWork.Douyin((7500000000000000012L + index * 3L).ToString()),
                    ShortWork.Douyin((7500000000000000013L + index * 3L).ToString()) };
                if (index != 0)
                    Require(room.Join(member, "QA controller " + index, playlist) &&
                        room.SetPlaybackPermission(member, true), "controller joins");
                Require(room.SetShortReservation(member, selection, Guid.NewGuid(), work, additional: extras),
                    "controller advertises up to three IDs");
                var plan = room.GetShortReservations().PreloadOrder(null).ToArray();
                Require(plan.Length == expected[index] && plan.Select(candidate => candidate.Url).Distinct().Count() == plan.Length,
                    "preload count and deduplication for " + (index + 1) + " controllers");
            }
            var snapshot = room.GetShortReservations();
            var packet = snapshot.Encode(true, true, true);
            using (var input = new BinaryReader(new MemoryStream(packet, 5, packet.Length - 5)))
            {
                var decoded = ShortReservations.Read(input, true, true, true);
                Require(decoded.Controllers.SequenceEqual(members) && decoded.Entries.All(entry => entry.Additional.Length == 2),
                    "negotiated fields survive route");
                Require(decoded.Entries.All(entry => entry.Work.CoverUrl == null && entry.Work.Title == null),
                    "title and poster URL remain local");
            }
            packet = snapshot.Encode(true, true);
            using (var input = new BinaryReader(new MemoryStream(packet, 5, packet.Length - 5)))
            {
                var decoded = ShortReservations.Read(input, true, true);
                Require(!decoded.HasLookahead && decoded.Entries.All(entry => entry.Additional.Length == 0),
                    "existing client reads the original layout");
            }
            var before = room.Playback;
            var guest = members[5];
            var x = snapshot.Entries.Single(entry => entry.Member == guest);
            var token = Guid.NewGuid();
            Require(!snapshot.PreloadOrder(null).Any(work => work.Url == x.Work.Url), "sixth controller was not prefetched");
            Require(room.UseShortReservation(guest, selection, x.Token, Guid.Empty, before.Revision, true, token) == ShortResult.Applied &&
                room.GetShortReservations().ChangeActor == guest && room.GetShortReservations().ChangeToken == token &&
                room.GetShortReservations().Controllers.First() == guest, "sixth controller takes over and becomes first");
            Require(room.PublishShortWork(owner, selection, head, Guid.Empty, before.Revision, token: Guid.NewGuid()) == ShortResult.Stale,
                "previous selection cannot take over on a delayed packet");
            selection = room.Playback.Viewing.Short.Selection;
            Require(room.PublishShortWork(owner, selection, head, Guid.Empty, room.Playback.Revision) == ShortResult.Applied,
                "a new operation can take back control");
            selection = room.Playback.Viewing.Short.Selection;
            Require(room.MoveShortHistory(guest, selection, false, room.Playback.Revision, Guid.NewGuid()) == ShortResult.Applied &&
                room.GetShortReservations().Forward[0].Url == head.Url && room.GetShortReservations().Controllers.First() == owner &&
                room.GetShortReservations().PreloadOrder(x.Work).First().Url == head.Url, "history leads the plan without changing priority");
            Require(room.SetPlaybackPermission(guest, false) && !room.GetShortReservations().Controllers.Contains(guest),
                "revocation removes preload allocation");
            Console.WriteLine("PASS 1-6 controller budgets, legacy and extended wire layout, private metadata, handoff and forward history");
        }

        private static void RetainLookaheadAcrossSelections()
        {
            var owner = Guid.NewGuid();
            var guest = Guid.NewGuid();
            var playlist = EpisodePlaylist.FromSources(new EpisodeSource[0]);
            var room = new Room(owner, "QA owner", playlist, settings: new RoomSettings(RoomMode.ShortVideo, false));
            Require(room.Join(guest, "QA guest", playlist) && room.SetPlaybackPermission(guest, true), "second controller joins");
            var a = ShortWork.Douyin("7500000000000000001");
            var b = ShortWork.Bilibili("BV1Kb411W75N", 2);
            var c = ShortWork.Douyin("7500000000000000003");
            var d = ShortWork.Douyin("7500000000000000004");
            var token = Guid.NewGuid();
            var guestToken = Guid.NewGuid();
            var before = room.Playback.Viewing.Short.Selection;
            Require(room.SetShortReservation(owner, before, token, a, additional: new[] { b, c }) &&
                room.SetShortReservation(guest, before, guestToken, a, additional: new[] { d }),
                "both owners advertise candidates behind A");
            Require(room.UseShortReservation(owner, before, token, Guid.Empty) == ShortResult.Applied, "owner selects A");
            var snapshot = room.GetShortReservations();
            Require(snapshot.PreloadOrder(a).Select(work => work.Url).SequenceEqual(new[] { b.Url, c.Url, d.Url }),
                "the first snapshot retains both owners' tails");
            var extendedPacket = snapshot.Encode(true, true, true);
            using (var input = new BinaryReader(new MemoryStream(extendedPacket, 5, extendedPacket.Length - 5)))
                Require(ShortReservations.Read(input, true, true, true).PreloadOrder(a).First().Url == b.Url,
                    "negotiated follower also sees B");
            var legacyPacket = snapshot.Encode(true, true);
            using (var input = new BinaryReader(new MemoryStream(legacyPacket, 5, legacyPacket.Length - 5)))
                Require(ShortReservations.Read(input, true, true).Entries.Length == 0,
                    "legacy peer does not see preview-only reservations");
            Require(room.UseShortReservation(owner, before, token, Guid.Empty) == ShortResult.Stale &&
                room.UseShortReservation(owner, snapshot.Selection, token, Guid.Empty) == ShortResult.Unavailable,
                "the old token cannot select B on either round");
            Require(snapshot.PreloadOrder(a, (entry, work) => work.Url != b.Url).Select(work => work.Url)
                .SequenceEqual(new[] { c.Url, d.Url }), "an invalidated individual work cannot occupy a preload slot");
            Require(room.SetShortReservation(guest, before, guestToken, null) &&
                !room.GetShortReservations().PreloadOrder(a).Any(work => work.Url == d.Url),
                "withdrawal of the original recommendation also removes its carried preview");
            var newToken = Guid.NewGuid();
            Require(room.SetShortReservation(owner, snapshot.Selection, newToken, b, additional: new[] { c }) &&
                !room.SetShortReservation(owner, before, token, null) &&
                room.UseShortReservation(owner, snapshot.Selection, newToken, Guid.Empty) == ShortResult.Applied &&
                room.GetShortReservations().PreloadOrder(b).Single().Url == c.Url,
                "re-announcing B does not disturb C, and a stale withdrawal cannot erase the replacement");
            Require(room.SetShortReservation(owner, room.GetShortReservations().Selection, newToken, null) &&
                !room.GetShortReservations().PreloadOrder(b).Any(), "a real empty plan is applied");
            Console.WriteLine("PASS first snapshot preserves B and C, follower wire, per-work filtering and stale token fencing");
        }

        private static void Pump()
        {
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate { }));
        }

        private static void Require(bool value, string message)
        {
            if (!value)
                throw new InvalidOperationException(message);
        }
    }
}
