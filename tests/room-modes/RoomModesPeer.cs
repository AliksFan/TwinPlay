using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace TwinPlay
{
    internal sealed class RoomModesPeer
    {
        private readonly Guid id = Guid.NewGuid();
        private readonly List<Stream> streams = new List<Stream>();
        private readonly AutoResetEvent resultReady = new AutoResetEvent(false);
        private HostSession host;
        private GuestSession guest;
        private RelayHostTransport relay;
        private Member[] members;
        private PlaybackState state;
        private CinemaResult cinemaResult;
        private long assignedEntryId;
        private ShortResult shortResult;
        private ShortReservations reservations;
        private string chat = "";
        private int admissions;
        private bool chatReady;
        private EpisodeReference fixtureLocal;

        private static EpisodeSource Online(int part) { return new EpisodeSource("BV1Kb411W75N", part, 9981, "本机标题"); }

        public static int Main(string[] args)
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            var peer = new RoomModesPeer();
            peer.fixtureLocal = EpisodeReference.FromSource(new EpisodeSource(
                Environment.GetEnvironmentVariable("TWINPLAY_ROOM_MODES_FIXTURE")));
            try
            {
                if (args[0] == "host")
                    peer.OpenHost(args[1], bool.Parse(args[2]), (RoomMode)Enum.Parse(typeof(RoomMode), args[3]));
                else
                    peer.OpenGuest(args[0], args[1]);
                string line;
                while ((line = Console.ReadLine()) != null)
                    Console.WriteLine(peer.Execute(line.Split(' ')));
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
            finally
            {
                if (peer.guest != null)
                    peer.guest.Exit();
                if (peer.host != null)
                    peer.host.End();
                if (peer.relay != null)
                    peer.relay.Dispose();
            }
        }

        private void OpenHost(string localPath, bool defaultControl, RoomMode mode)
        {
            var local = new EpisodeSource(localPath);
            var playlist = EpisodePlaylist.FromSources(new[] { local, null, Online(2), null, Online(2), null, null, Online(3) });
            relay = RelayHostTransport.Open(stream =>
            {
                lock (streams)
                    streams.Add(stream);
                host.AcceptRelay(stream);
            }, null);
            var initial = new PlaybackState(0, false, 130, PlaybackState.Now, 5, 0, 0, true, playlist.Length);
            host = new HostSession(null, id, "host", playlist, initial, (s, m) => Volatile.Write(ref members, m),
                (s, p) => Volatile.Write(ref state, p), (s, l) => { }, (s, j) => { }, relay,
                chatReceived: (s, entry) => Volatile.Write(ref chat, entry.Text),
                settings: new RoomSettings(mode, defaultControl),
                shortReservationsChanged: (s, snapshot) => Volatile.Write(ref reservations, snapshot));
            Console.WriteLine(id + " " + relay.Invitation);
        }

        private void OpenGuest(string name, string invitation)
        {
            guest = new GuestSession(null, null, id, name,
                (s, table, m, p) =>
                {
                    Volatile.Write(ref members, m);
                    Volatile.Write(ref state, p);
                    Interlocked.Increment(ref admissions);
                },
                (s, m) => Volatile.Write(ref members, m), (s, p) => Volatile.Write(ref state, p),
                (s, l) => { }, (s, result) => Console.Error.WriteLine(result), (s, f) => { },
                (s, source) => { }, (s, token, status) => { }, (s, token, table) => { },
                invitation: invitation, chatAvailable: (s, ready) => Volatile.Write(ref chatReady, ready),
                chatReceived: (s, entries) => Volatile.Write(ref chat, entries.Last().Text),
                cinemaEditReceived: (s, token, result, assignedId) =>
                {
                    cinemaResult = result;
                    assignedEntryId = assignedId;
                    resultReady.Set();
                },
                shortResult: (s, token, result) =>
                {
                    shortResult = result;
                    resultReady.Set();
                }, shortReservationsChanged: name == "legacy13" ? (Action<GuestSession, ShortReservations>)null :
                    (s, snapshot) => Volatile.Write(ref reservations, snapshot));
            guest.Start();
            Console.WriteLine(id);
        }

        private string Execute(string[] tokens)
        {
            var playback = Volatile.Read(ref state);
            var roster = Volatile.Read(ref members);
            switch (tokens[0])
            {
                case "view":
                    if (playback == null)
                        return "waiting";
                    var view = playback.Viewing;
                    return string.Join(" ", view.Mode, playback.Revision, playback.Slot,
                        playback.PositionAt(PlaybackState.Now).ToString("F3", CultureInfo.InvariantCulture),
                        playback.EpisodeRun, playback.Timeline, playback.Playing, view.CurrentCinemaEntryId,
                        view.CinemaFinished, view.DefaultCanControl,
                        string.Join(",", Enumerable.Range(1, view.Cinema.Length).Select(i => view.Cinema.At(i).Id)),
                        Volatile.Read(ref admissions), view.Cinema.Version);
                case "member":
                    if (roster == null)
                        return "waiting";
                    var member = roster.FirstOrDefault(m => m.Id == Guid.Parse(tokens[1]));
                    return member == null ? "missing" : string.Join(" ", roster.Length, member.CanControlPlayback,
                        member.IsReconnecting, member.CurrentSource.Kind, member.CurrentSource.Part);
                case "permission":
                    host.SetPlaybackPermission(Guid.Parse(tokens[1]), bool.Parse(tokens[2]));
                    return "ok";
                case "mode":
                    return host.SetRoomMode((RoomMode)Enum.Parse(typeof(RoomMode), tokens[1])).ToString();
                case "playback":
                    var action = (PlaybackAction)Enum.Parse(typeof(PlaybackAction), tokens[1]);
                    long observedRound = tokens.Length == 4 ? long.Parse(tokens[3]) : playback.EpisodeRun;
                    if (host != null)
                        host.RequestPlayback(action, double.Parse(tokens[2]), observedRound);
                    else
                        guest.RequestPlayback(action, double.Parse(tokens[2]), observedRound);
                    return "ok";
                case "rate":
                    return playback.Rate.ToString(CultureInfo.InvariantCulture);
                case "chat":
                    return Volatile.Read(ref chat);
                case "send":
                    if (host != null)
                        return host.SendChat(Guid.NewGuid(), tokens[1]).ToString();
                    return (Volatile.Read(ref chatReady) && guest.SendChat(Guid.NewGuid(), tokens[1])).ToString();
                case "drop":
                    lock (streams)
                        streams[int.Parse(tokens[1])].Dispose();
                    return "ok";
                case "personal":
                    var privatePlaylist = EpisodePlaylist.FromSources(new[] { null, null, null, null, Online(int.Parse(tokens[1])) });
                    if (host != null)
                        host.UpdatePlaylist(privatePlaylist);
                    else
                        guest.UpdatePlaylist(privatePlaylist);
                    return "ok";
                case "source":
                    var source = playback.Viewing.Cinema.At(int.Parse(tokens[1])).Source;
                    return string.Join(" ", source.Kind, source.Bvid ?? "-", source.Part);
                case "legacy":
                    return TryLegacy(tokens[1], byte.Parse(tokens[2])).ToString();
                case "short-view":
                    if (playback == null)
                        return "waiting";
                    var shortView = playback.Viewing.Short;
                    return string.Join(" ", playback.Viewing.Mode, shortView.Selection, playback.EpisodeRun,
                        playback.Timeline, shortView.Work == null ? "-" : shortView.Work.Url, shortView.EndBehavior,
                        shortView.EndStatus, shortView.LastManualLeaderId, shortView.AutomaticRequestId, playback.Playing,
                        Volatile.Read(ref admissions));
                case "short-behavior":
                    return host.SetShortEndBehavior((ShortEndBehavior)Enum.Parse(typeof(ShortEndBehavior), tokens[1])).ToString();
                case "short-end":
                    long selection = long.Parse(tokens[1]);
                    long round = long.Parse(tokens[2]);
                    long timeline = long.Parse(tokens[3]);
                    if (host != null)
                        host.ReportShortEnd(selection, round, timeline);
                    else
                        guest.ReportShortEnd(selection, round, timeline);
                    return "ok";
                case "short-publish":
                    return PublishShort(long.Parse(tokens[1]), tokens[2], Guid.Parse(tokens[3]));
                case "short-fail":
                    return PublishShort(long.Parse(tokens[1]), null, Guid.Parse(tokens[2]));
                case "reservations":
                    var snapshot = Volatile.Read(ref reservations);
                    return snapshot == null ? "waiting" : snapshot.Selection + " " +
                        string.Join(",", snapshot.Entries.Select(entry => entry.Member + "=" + entry.Token).OrderBy(value => value));
                case "reserve":
                    long at = long.Parse(tokens[1]);
                    var reservation = Guid.Parse(tokens[2]);
                    var work = tokens[3] == "-" ? null : ReadShortWork(tokens[3]);
                    if (host == null)
                        return guest.ReserveShortWork(at, reservation, work).ToString();
                    host.ReserveShortWork(at, reservation, work);
                    return "True";
                case "use-reservation":
                    long expected = long.Parse(tokens[1]);
                    var key = Guid.Parse(tokens[2]);
                    var request = Guid.Parse(tokens[3]);
                    if (host != null)
                        return host.UseShortReservation(expected, key, request).ToString();
                    if (!guest.UseShortReservation(Guid.NewGuid(), expected, key, request) || !resultReady.WaitOne(5000))
                        throw new InvalidOperationException("No response to the short reservation request.");
                    return shortResult.ToString();
                default:
                    var command = ReadEdit(tokens);
                    CinemaResult outcome;
                    long assigned;
                    if (host != null)
                        outcome = host.EditCinema(command, out assigned);
                    else
                    {
                        if (!guest.EditCinema(Guid.NewGuid(), command) || !resultReady.WaitOne(5000))
                            throw new InvalidOperationException("No response to the cinema request.");
                        outcome = cinemaResult;
                        assigned = assignedEntryId;
                    }
                    return tokens[0].EndsWith("-id", StringComparison.Ordinal) ? outcome + ":" + assigned : outcome.ToString();
            }
        }

        private string PublishShort(long selection, string locator, Guid request)
        {
            var work = locator == null ? null : ReadShortWork(locator);
            if (host != null)
                return (work == null ? host.FailShortAdvance(selection, request) : host.PublishShortWork(selection, work, request)).ToString();
            var token = Guid.NewGuid();
            bool queued = work == null ? guest.FailShortAdvance(token, selection, request) :
                guest.PublishShortWork(token, selection, work, request);
            if (!queued || !resultReady.WaitOne(5000))
                throw new InvalidOperationException("No response to the short-video request.");
            return shortResult.ToString();
        }

        private static ShortWork ReadShortWork(string locator)
        {
            var parts = locator.Split(':');
            switch (parts[0])
            {
                case "bv": return ShortWork.Bilibili("BV1Kb411W75N", int.Parse(parts[1]));
                case "ep": return ShortWork.Bangumi(long.Parse(parts[1]));
                case "dy": return ShortWork.Douyin(parts[1]);
                default: throw new ArgumentException(locator);
            }
        }

        private static Message TryLegacy(string invitation, byte version)
        {
            using (var stream = RelayTransport.Connect(invitation, CancellationToken.None))
            {
                var packet = Wire.RelayHello(Guid.NewGuid(), "v0.2.0", Guid.NewGuid(), false);
                packet[5] = version;
                stream.Write(packet, 0, packet.Length);
                using (var response = Wire.Read(stream))
                {
                    var message = (Message)response.ReadByte();
                    Wire.RequireEnd(response);
                    return message;
                }
            }
        }

        private CinemaEntry ParseLayoutEntry(string token)
        {
            if (token == "local")
                return new CinemaEntry(0, fixtureLocal);
            if (token.StartsWith("web:", StringComparison.Ordinal))
                return new CinemaEntry(0, EpisodeReference.FromSource(Online(int.Parse(token.Substring(4)))));
            if (token == "bangumi")
                return new CinemaEntry(0, EpisodeReference.FromSource(new EpisodeSource(123L, 456L, part: 7)));
            return new CinemaEntry(long.Parse(token), default(EpisodeReference));
        }

        private CinemaCommand ReadEdit(string[] tokens)
        {
            switch (tokens[0])
            {
                case "set":
                case "set-id":
                    return CinemaCommand.Set(int.Parse(tokens[1]), long.Parse(tokens[2]),
                        tokens[3] == "local" ? fixtureLocal : EpisodeReference.FromSource(Online(int.Parse(tokens[3]))));
                case "insert":
                case "insert-id":
                    return CinemaCommand.Insert(int.Parse(tokens[1]), long.Parse(tokens[2]),
                        tokens[3] == "local" ? fixtureLocal : EpisodeReference.FromSource(Online(int.Parse(tokens[3]))));
                case "move":
                    return CinemaCommand.Move(long.Parse(tokens[1]), int.Parse(tokens[2]), long.Parse(tokens[3]));
                case "clear":
                    return CinemaCommand.Clear(long.Parse(tokens[1]), tokens.Length == 3 ? long.Parse(tokens[2]) : (long?)null);
                case "select":
                    return CinemaCommand.Select(long.Parse(tokens[1]));
                case "layout":
                case "layout-id":
                    var layout = tokens.Skip(3).Select(ParseLayoutEntry).ToArray();
                    return CinemaCommand.Layout(long.Parse(tokens[1]), layout,
                        tokens[2] == "-" ? (long?)null : long.Parse(tokens[2]));
                default:
                    throw new ArgumentException(tokens[0]);
            }
        }
    }
}
