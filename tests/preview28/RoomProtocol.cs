using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace TwinPlay
{
    internal static class RoomProtocolTests
    {
        private const string Bvid = "BV1Kb411W75N";
        private static readonly Guid HostId = Guid.NewGuid();
        private static readonly Guid GuestId = Guid.NewGuid();
        private static readonly Guid ThirdId = Guid.NewGuid();

        public static int Main(string[] args)
        {
            try
            {
                var address = IPAddress.Parse(args[0]);
                var local = new EpisodeSource(Path.GetFullPath(args[1]));
                var upload = new EpisodeSource(Bvid, 2, 92827, "Private upload title") { Offset = 2.5 };
                var bangumi = new EpisodeSource(29096, 1540, part: 4, cid: 371, title: "Private episode title");
                TestHost(address, local, upload, bangumi);
                TestGuest(address, local, upload);
                TestSnapshotLimit(upload);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void Check(bool condition, string label)
        {
            if (!condition)
                throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }

        private static EpisodePlaylist List(params EpisodeSource[] slots)
        {
            return EpisodePlaylist.FromSources(slots);
        }

        private static void TestHost(IPAddress address, EpisodeSource local, EpisodeSource upload, EpisodeSource bangumi)
        {
            Check(local.IsAvailable, "fixture is available");
            PlaybackState latest = null;
            var host = new HostSession(address, HostId, "Host", List(local, null, upload, null, bangumi, null), null,
                (s, m) => { }, (s, state) => Volatile.Write(ref latest, state), (s, l) => { }, (s, j) => { });
            try
            {
                using (var guest = new Peer(address, GuestId))
                using (var third = new Peer(address, ThirdId))
                {
                    Member[] members;
                    PlaybackState first;
                    byte[] payload;
                    var snapshot = guest.Admit(out members, out first, out payload);
                    Check(snapshot.Length == 6 && snapshot.At(1).Kind == EpisodeKind.Missing &&
                        snapshot.At(2).Kind == EpisodeKind.Missing && snapshot.At(3).Bvid == Bvid &&
                        snapshot.At(3).Part == 2 && snapshot.At(4).Kind == EpisodeKind.Missing &&
                        snapshot.At(5).EpisodeId == 29096 && snapshot.At(5).Part == 4 &&
                        snapshot.At(6).Kind == EpisodeKind.Missing, "admission preserves all six exact redacted slots");
                    var text = Encoding.UTF8.GetString(payload);
                    var sources = snapshot.CopySources();
                    Check(!text.Contains(local.FilePath) && !text.Contains("Private") && sources[0] == null &&
                        sources[2].Cid == 0 && sources[2].Offset == 0 && sources[4].SeasonId == 0,
                        "admission strips local file data and private web metadata");
                    Check(members[0].CurrentSource.Kind == EpisodeKind.Local &&
                        members[1].CurrentSource.Kind == EpisodeKind.Missing && first.NextSlot == 3 && first.LastSlot == 6,
                        "first roster and state use authoritative, redacted guest availability");

                    third.Admit(out members, out first, out payload);
                    Check(members.Length == 3 && first.NextSlot == 3, "second guest sees the same initial navigation");
                    third.Send(Wire.Playlist(List(null, local, null, null, null, null)));
                    var changed = guest.State(state => state.NextSlot == 2);
                    Check(changed.LastSlot == 6 && changed.Slot == 1 && changed.EpisodeRun == 0,
                        "independent edit updates nearest target across peers without extending the table");

                    guest.Send(Wire.PlaybackRequest(PlaybackAction.NextEpisode, 2, 0));
                    guest.Barrier();
                    Check(Volatile.Read(ref latest).Slot == 1, "room rejects navigation by a following guest");
                    host.SetPlaybackPermission(GuestId, true);
                    host.RequestPlayback(PlaybackAction.Seek, 7, 0);
                    guest.Send(Wire.PlaybackRequest(PlaybackAction.NextEpisode, 3, 0));
                    guest.Barrier();
                    Check(Volatile.Read(ref latest).Slot == 1, "room rejects a target made stale by a closer source");
                    guest.Send(Wire.PlaybackRequest(PlaybackAction.NextEpisode, 2, 0));
                    var paused = third.State(state => state.Slot == 2);
                    Check(!paused.Playing && paused.Position == 0 && paused.PreviousSlot == 1 && paused.NextSlot == 3 &&
                        paused.EpisodeRun == 1 && paused.Timeline == 2,
                        "authorized missing-source guest navigates to third member's source at zero while paused");

                    host.RequestPlayback(PlaybackAction.Play, 0, 1);
                    guest.Send(Wire.PlaybackRequest(PlaybackAction.NextEpisode, 3, 0));
                    guest.Barrier();
                    Check(Volatile.Read(ref latest).Slot == 2 && Volatile.Read(ref latest).Playing,
                        "room rejects a request from a previous episode run");
                    guest.Send(Wire.PlaybackRequest(PlaybackAction.NextEpisode, 3, 1));
                    var playing = third.State(state => state.Slot == 3);
                    Check(playing.Playing && playing.Position == 0 && playing.PreviousSlot == 2 && playing.NextSlot == 5,
                        "navigation while playing starts at zero and skips the shared gap");
                    guest.Send(Wire.PlaybackRequest(PlaybackAction.PreviousEpisode, 2, 2));
                    Check(third.State(state => state.EpisodeRun == 3).Slot == 2, "previous episode picks the nearest source behind");
                    host.UpdatePlaylist(List(local, null, upload, null, null, null));
                    Check(guest.State(state => state.EpisodeRun == 3 && state.Slot == 2 && state.NextSlot == 3).Slot == 2,
                        "host updates ordinary room state while guest stays connected");

                    using (var replacement = new Peer(address, ThirdId))
                    {
                        var replacementTable = replacement.Admit(out members, out first, out payload);
                        Check(replacementTable.At(2).Kind == EpisodeKind.Missing &&
                            members.Single(member => member.Id == ThirdId).CurrentSource.Kind == EpisodeKind.Missing,
                            "same identity reconnect uses the new snapshot and drops old availability");
                        third.Dispose();
                        replacement.Barrier();
                        Check(guest.State(state => state.Slot == 2 && state.NextSlot == 3).PreviousSlot == 1,
                            "old peer detach leaves the current replacement connected");
                    }
                }
            }
            finally { host.End(); }

            CheckJoinShape(address, List(local, local), 2, "purely local host sends two empty slots");
            CheckJoinShape(address, List(null, null, null), 3, "all-empty host sends three empty slots");
            CheckJoinShape(address, List(), 0, "zero-slot host sends zero slots");
        }

        private static void CheckJoinShape(IPAddress address, EpisodePlaylist hostPlaylist, int length, string label)
        {
            var host = new HostSession(address, HostId, "Host", hostPlaylist, null,
                (s, m) => { }, (s, state) => { }, (s, l) => { }, (s, j) => { });
            try
            {
                using (var peer = new Peer(address, GuestId))
                {
                    Member[] members;
                    PlaybackState state;
                    byte[] packet;
                    var playlist = peer.Admit(out members, out state, out packet);
                    Check(playlist.Length == length && !playlist.CanShare &&
                        Enumerable.Range(1, length).All(slot => !playlist.HasVideo(slot)) &&
                        members[1].CurrentSource.Kind == EpisodeKind.Missing, label);
                }
                using (var peer = new Peer(address, GuestId, version: 9))
                using (var input = Wire.Read(peer.Stream))
                    Check((Message)input.ReadByte() == Message.Incompatible, "real host explicitly refuses protocol 9");
            }
            finally { host.End(); }
        }

        private static void TestGuest(IPAddress address, EpisodeSource local, EpisodeSource upload)
        {
            var members = new[] { new Member(HostId, "Host", true, true), new Member(GuestId, "Guest", false, false) };
            var snapshot = Wire.Encode(Message.JoinedPlaylist, List(upload, null).Write);
            var roster = Wire.Roster(members);
            var state = Wire.Playback(new PlaybackState(0, false, 0, PlaybackState.Now, 1, 0, 0, false, 2));
            var heartbeat = Wire.Playback(new PlaybackState(1, false, 0, PlaybackState.Now, 1, 0, 0, false, 2));
            RunGuest(address, new[] { Wire.Encode(Message.Incompatible) }, 0, 0, "版本不匹配");
            RunGuest(address, new[] { Wire.Encode(Message.Full) }, 0, 0, "房间已满");
            RunGuest(address, new[] { roster, snapshot, state }, 0, 0, "连接失败");
            RunGuest(address, new[] { snapshot, roster }, 0, 0, "连接失败");
            RunGuest(address, new[] { snapshot.Take(snapshot.Length - 1).ToArray() }, 0, 0, "连接失败");
            RunGuest(address, new[] { Wire.Encode(Message.JoinedPlaylist, List(local).Write), roster, state }, 0, 0, "连接失败");
            RunGuest(address, new[] { snapshot, roster, state, heartbeat, snapshot }, 1, 1, "连接已中断");
        }

        private static void TestSnapshotLimit(EpisodeSource upload)
        {
            var full = List(Enumerable.Repeat(upload, EpisodePlaylist.MaxSlots).ToArray());
            var packet = Wire.Encode(Message.JoinedPlaylist, full.Write);
            using (var input = Wire.Read(new MemoryStream(packet, false)))
            {
                var kind = (Message)input.ReadByte();
                var snapshot = EpisodePlaylist.ReadPublic(input);
                Wire.RequireEnd(input);
                Check(kind == Message.JoinedPlaylist && snapshot.Length == EpisodePlaylist.MaxSlots &&
                    snapshot.At(EpisodePlaylist.MaxSlots).Bvid == Bvid, "admission carries a full 4096-slot public table");
            }
            var cinema = new Room(HostId, "Host", full, settings: new RoomSettings(RoomMode.Cinema));
            var cinemaPacket = Wire.Playback(cinema.Playback);
            using (var input = Wire.Read(new MemoryStream(cinemaPacket, false)))
            {
                Check((Message)input.ReadByte() == Message.PlaybackState, "full cinema uses the playback snapshot");
                var snapshot = Wire.ReadPlayback(input).Viewing;
                Check(snapshot.Cinema.Length == EpisodePlaylist.MaxSlots &&
                    snapshot.Cinema.At(EpisodePlaylist.MaxSlots).Source.Bvid == Bvid &&
                    snapshot.Cinema.At(EpisodePlaylist.MaxSlots).Id != snapshot.CurrentCinemaEntryId,
                    "full 4096-entry cinema survives the wire payload bound with distinct duplicate-work IDs");
            }
        }

        private static void RunGuest(IPAddress address, byte[][] packets, int expectedJoins, int expectedUpdates, string resultText)
        {
            var listener = new TcpListener(address, Network.Port);
            listener.Start();
            try
            {
                using (var finished = new ManualResetEventSlim())
                {
                    int joins = 0;
                    int updates = 0;
                    bool complete = false;
                    string result = null;
                    var guest = new GuestSession(address, address, GuestId, "Guest",
                        (session, playlist, members, state) =>
                        {
                            complete = playlist.Length == 2 && playlist.At(1).Bvid == Bvid && members.Length == 2 &&
                                state.Slot == 1 && state.Revision == 0;
                            joins++;
                        },
                        (s, m) => { }, (s, state) => updates++, (s, l) => { },
                        (s, reason) => { result = reason; finished.Set(); },
                        (s, f) => { }, (s, source) => { }, (s, id, status) => { }, (s, id, list) => { });
                    guest.Start();
                    using (var socket = listener.AcceptTcpClient())
                    {
                        Network.Configure(socket);
                        var stream = socket.GetStream();
                        using (var input = Wire.Read(stream))
                            Check((Message)input.ReadByte() == Message.Hello && Wire.IsCompatible(input),
                                "real guest declares the current room protocol");
                        foreach (var packet in packets)
                            stream.Write(packet, 0, packet.Length);
                        socket.Client.Shutdown(SocketShutdown.Send);
                        Check(finished.Wait(5000) && result.Contains(resultText) &&
                            joins == expectedJoins && updates == expectedUpdates && (joins == 0 || complete),
                            "guest admission and sync counts " + expectedJoins + "/" + expectedUpdates + " with " + resultText);
                    }
                }
            }
            finally { listener.Stop(); }
        }

        private sealed class Peer : IDisposable
        {
            private readonly TcpClient socket = new TcpClient(AddressFamily.InterNetwork);
            private readonly Guid id;
            public readonly NetworkStream Stream;

            public Peer(IPAddress address, Guid id, int? version = null)
            {
                this.id = id;
                socket.Client.Bind(new IPEndPoint(address, 0));
                Network.Configure(socket);
                socket.Connect(address, Network.Port);
                Stream = socket.GetStream();
                var hello = Wire.Hello(id, "Protocol fixture");
                if (version.HasValue)
                    Buffer.BlockCopy(BitConverter.GetBytes(version.Value), 0, hello, 5, sizeof(int));
                Send(hello);
            }

            public void Send(byte[] packet) { Stream.Write(packet, 0, packet.Length); }
            public void Dispose() { socket.Close(); }

            public EpisodePlaylist Admit(out Member[] members, out PlaybackState state, out byte[] payload)
            {
                EpisodePlaylist snapshot;
                using (var input = Read(Message.JoinedPlaylist))
                {
                    payload = ((MemoryStream)input.BaseStream).ToArray();
                    snapshot = EpisodePlaylist.ReadPublic(input);
                    Wire.RequireEnd(input);
                }
                using (var input = Read(Message.Roster))
                    members = Wire.ReadRoster(input, id);
                using (var input = Read(Message.PlaybackState))
                    state = Wire.ReadPlayback(input);
                return snapshot;
            }

            private BinaryReader Read(Message expected)
            {
                var input = Wire.Read(Stream);
                var actual = (Message)input.ReadByte();
                if (actual == expected)
                    return input;
                input.Dispose();
                throw new InvalidDataException("Expected " + expected + ", received " + actual);
            }

            public PlaybackState State(Func<PlaybackState, bool> matches)
            {
                return Until(Message.PlaybackState, Wire.ReadPlayback, matches);
            }

            public void Barrier()
            {
                var now = PlaybackState.Now;
                Send(Wire.Encode(Message.ClockRequest, output => output.Write(now)));
                Until(Message.ClockReply, input => input.ReadDouble(), sent => sent == now);
            }

            private T Until<T>(Message expected, Func<BinaryReader, T> read, Func<T, bool> matches)
            {
                var stop = PlaybackState.Now + 5;
                while (PlaybackState.Now < stop)
                    using (var input = Wire.Read(Stream))
                        if ((Message)input.ReadByte() == expected)
                        {
                            var value = read(input);
                            if (matches(value))
                                return value;
                        }
                throw new TimeoutException("Waiting for " + expected);
            }
        }
    }
}
