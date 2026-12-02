using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;

namespace TwinPlay
{
    // Run against the real TLS relay with a loopback endpoint and an isolated client configuration.
    internal static class RelayRoomProtocolTests
    {
        private const string Bvid = "BV1Kb411W75N";
        private const string Ended = "房主已结束房间。";

        public static int Main(string[] args)
        {
            try
            {
                Run(new EpisodeSource(Path.GetFullPath(args[0])));
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void Run(EpisodeSource local)
        {
            Check(local.IsAvailable, "local fixture exists");
            var upload = new EpisodeSource(Bvid, 2, 9981, "Private title") { Offset = 5 };
            var sources = EpisodePlaylist.FromSources(new[] { local, upload, null });
            var connections = new AcceptedStreams();
            var first = new Guest("first");
            var second = new Guest("second");
            Member[] roster = null;
            PlaybackState playback = null;
            AlignmentJob alignment = null;

            using (var relay = RelayHostTransport.Open(connections.Accept, null))
            {
                var invitation = relay.Invitation;
                var host = new HostSession(null, Guid.NewGuid(), "host", sources, null,
                    (s, m) => Volatile.Write(ref roster, m), (s, p) => Volatile.Write(ref playback, p),
                    (s, l) => { }, (s, job) => Volatile.Write(ref alignment, job), relay);
                connections.Host = host;
                try
                {
                    first.Start(invitation);
                    Wait(() => first.AppliedPlaylists == 1, "first guest admits once");
                    second.Start(invitation);
                    Wait(() => second.AppliedPlaylists == 1 && first.Members.Length == 3, "second guest sees one three-member room");
                    var table = first.InitialPlaylist;
                    Check(table.Length == 3 && table.At(1).Kind == EpisodeKind.Missing &&
                        table.At(2).Bvid == Bvid && table.At(2).Part == 2 && table.CopySources()[1].Cid == 0 &&
                        table.CopySources()[1].Offset == 0, "first admission redacts local file and private web fields");
                    first.Session.UpdatePlaylist(EpisodePlaylist.FromSources(new[] { local, local, local }));
                    Wait(() => MemberById(Volatile.Read(ref roster), first.Session.Id).CurrentSource.Kind == EpisodeKind.Local,
                        "first guest publishes local supplement metadata");

                    var source = new AlignmentSource(Guid.NewGuid(), 0, 1);
                    host.SetAlignmentSource(source);
                    Wait(() => source.SameAs(second.Source), "alignment identity crosses TLS relay");
                    var request = new AlignmentRequest(Guid.NewGuid(), source);
                    second.Session.RequestAlignment(request);
                    Wait(() => Volatile.Read(ref alignment) != null, "alignment request reaches host");
                    byte[] jpeg = FixtureJpeg();
                    Check(jpeg.Length > ComparisonFrame.ChunkBytes && jpeg.Length <= ComparisonFrame.MaxBytes,
                        "comparison fixture requires multiple room packets");
                    Check(host.SendAlignment(alignment, new ComparisonFrame(request.Id, 10, 11, jpeg), AlignmentStatus.Complete),
                        "host queues comparison frame");
                    Wait(() => second.Frame != null && second.AlignmentComplete, "guest receives frame and completion");
                    Check(second.Frame.Request == request.Id && second.Frame.Jpeg.SequenceEqual(jpeg),
                        "comparison JPEG arrives byte-for-byte");

                    host.SetPlaybackPermission(first.Session.Id, true);
                    host.RequestPlayback(PlaybackAction.Play, 0, 0);
                    Wait(() => first.Playback.Playing && MemberById(first.Members, first.Session.Id).CanControlPlayback,
                        "first guest receives control permission");
                    first.Session.RequestPlayback(PlaybackAction.Seek, 12, 0);
                    Wait(() => second.Playback.Position >= 12 && second.Playback.Playing, "authorized guest seek reaches second guest");

                    first.HoldReconnect.Reset();
                    connections.At(0).Dispose();
                    Wait(() => first.Reconnects == 1 && MemberById(second.Members, first.Session.Id).IsReconnecting,
                        "only first guest enters reconnecting state");
                    var before = first.Playback;
                    double position = before.PositionAt(PlaybackState.Now);
                    host.UpdatePlaylist(EpisodePlaylist.FromSources(new[] { upload, local, null }));
                    host.RequestPlayback(PlaybackAction.SwitchEpisode, 2, 0);
                    host.RequestPlayback(PlaybackAction.Pause, 0, 1);
                    host.RequestPlayback(PlaybackAction.Seek, 21.5, 1);
                    host.RequestPlayback(PlaybackAction.SetRate, 1.5, 1);
                    host.SetPlaybackPermission(first.Session.Id, false);
                    Wait(() => IsPausedSnapshot(second.Playback) && !MemberById(second.Members, first.Session.Id).CanControlPlayback,
                        "second guest gets episode, paused position, rate and offline revocation");
                    Thread.Sleep(250);
                    Check(first.Playback == before && before.Playing && before.PositionAt(PlaybackState.Now) > position + 0.20,
                        "disconnected guest retains advancing local playback clock");

                    RejectResume(invitation, first.Session.Id);
                    Check(roster.Length == 3 && MemberById(roster, first.Session.Id).IsReconnecting,
                        "incorrect recovery credential cannot replace the offline member");
                    first.HoldReconnect.Set();
                    Wait(() => first.Resumes == 1 && IsPausedSnapshot(first.Playback), "first guest resumes latest paused snapshot");
                    Check(first.AppliedPlaylists == 1 && first.Members.Length == 3 &&
                        first.Members.Select(member => member.Id).Distinct().Count() == 3, "resume skips table import and preserves member identity");
                    var resumed = MemberById(first.Members, first.Session.Id);
                    Check(resumed.CurrentSource.Kind == EpisodeKind.Local && !resumed.CanControlPlayback && !resumed.IsReconnecting,
                        "resumed guest retains supplement and receives revoked permission");
                    first.Session.RequestPlayback(PlaybackAction.Seek, 80, 1);
                    first.Session.RequestPlaylist(Guid.NewGuid(), second.Session.Id);
                    Wait(() => first.PlaylistReply, "host processes messages sent after the unauthorized seek");
                    Check(IsPausedSnapshot(Volatile.Read(ref playback)), "host enforces the offline revocation after resume");

                    host.SetPlaybackPermission(first.Session.Id, true);
                    Wait(() => MemberById(first.Members, first.Session.Id).CanControlPlayback, "guest receives new control grant");
                    var activeFirstStream = connections.Latest();
                    first.HoldReconnect.Reset();
                    activeFirstStream.Dispose();
                    Wait(() => first.Reconnects == 2 && MemberById(second.Members, first.Session.Id).IsReconnecting,
                        "same guest can reconnect again");
                    first.Session.RequestPlayback(PlaybackAction.SetRate, 2, 1);
                    Check(IsPausedSnapshot(first.Playback) && first.Playback.PositionAt(PlaybackState.Now) == 21.5,
                        "paused guest holds its local clock during disconnect");
                    host.RequestPlayback(PlaybackAction.Play, 0, 1);
                    Wait(() => second.Playback.Playing, "second guest follows while first is disconnected");
                    first.HoldReconnect.Set();
                    Wait(() => first.Resumes == 2 && first.Playback.Playing, "guest resumes latest playing snapshot");
                    long resumedRevision = first.Playback.Revision;
                    first.Session.RequestPlayback(PlaybackAction.Seek, 30, 1);
                    Wait(() => Volatile.Read(ref playback).Revision > resumedRevision && second.Playback.Position >= 30, "new controls work after resume");
                    Check(playback.Rate == 1.5 && second.Playback.Rate == 1.5 && second.Reconnects == 0,
                        "offline control is discarded and second guest stays connected");

                    first.Session.Exit();
                    Wait(() => Volatile.Read(ref roster).Length == 2 && second.Members.Length == 2, "explicit leave removes member promptly");

                    second.HoldReconnect.Reset();
                    connections.At(1).Dispose();
                    Wait(() => second.Reconnects == 1, "second guest detects a disconnect before host ends");
                    host.End();
                    second.HoldReconnect.Set();
                    Wait(() => second.Finished == Ended, "reconnecting guest stops on explicit room end");
                    TestFirstAdmissionRetry(invitation, sources);
                }
                finally
                {
                    first.Stop();
                    second.Stop();
                    host.End();
                }
            }
        }

        private static void TestFirstAdmissionRetry(string endedInvitation, EpisodePlaylist sources)
        {
            var connections = new AcceptedStreams();
            using (var relay = RelayHostTransport.Open(connections.Accept, null))
            {
                Check(relay.Invitation != endedInvitation, "new room uses independent invitation");
                RejectEnded(endedInvitation);
                Member[] roster = null;
                var host = new HostSession(null, Guid.NewGuid(), "next host", sources, null,
                    (s, members) => Volatile.Write(ref roster, members), (s, state) => { }, (s, l) => { }, (s, j) => { }, relay);
                connections.Host = host;
                var guest = new Guest("in room at end");
                try
                {
                    var id = Guid.NewGuid();
                    var hello = Wire.RelayHello(id, "first attempt", Guid.NewGuid(), false);
                    using (var stream = RelayTransport.Connect(relay.Invitation))
                    {
                        stream.Write(hello, 0, hello.Length);
                        ReadInitialPlaylist(stream);
                    }
                    Wait(() => MemberById(Volatile.Read(ref roster), id).IsReconnecting,
                        "interrupted first admission reserves the room member");
                    host.UpdatePlaylist(EpisodePlaylist.FromSources(new EpisodeSource[0]));
                    using (var stream = RelayTransport.Connect(relay.Invitation))
                    {
                        stream.Write(hello, 0, hello.Length);
                        var retryPlaylist = ReadInitialPlaylist(stream);
                        Check(retryPlaylist.Length == sources.Length && retryPlaylist.At(2).Bvid == Bvid,
                            "same first-admission credential receives the original table after a lost reply");
                        using (var response = Wire.Read(stream))
                        {
                            Check((Message)response.ReadByte() == Message.RelayRoster && Wire.ReadRoster(response, id, true).Length == 2,
                                "same first-admission retry creates no duplicate");
                        }
                        Wire.Read(stream).Dispose();
                        var leave = Wire.Encode(Message.Leave);
                        stream.Write(leave, 0, leave.Length);
                        Wait(() => Volatile.Read(ref roster).Length == 1, "retried admission can leave normally");
                    }

                    guest.Start(relay.Invitation);
                    Wait(() => guest.AppliedPlaylists == 1, "connected guest joins the new room");
                    host.End();
                    Wait(() => guest.Finished == Ended && guest.Reconnects == 0, "host dissolution closes a connected guest without a retry");
                }
                finally
                {
                    guest.Stop();
                    host.End();
                }
            }
        }

        private static EpisodePlaylist ReadInitialPlaylist(Stream stream)
        {
            using (var response = Wire.Read(stream))
            {
                if ((Message)response.ReadByte() != Message.JoinedPlaylist)
                    throw new InvalidDataException("First admission did not include a playlist.");
                var playlist = EpisodePlaylist.ReadPublic(response);
                Wire.RequireEnd(response);
                return playlist;
            }
        }

        private static void RejectResume(string invitation, Guid id)
        {
            using (var stream = RelayTransport.Connect(invitation))
            {
                var hello = Wire.RelayHello(id, "unrecognized", Guid.NewGuid(), true);
                stream.Write(hello, 0, hello.Length);
                using (var response = Wire.Read(stream))
                {
                    Check((Message)response.ReadByte() == Message.ResumeRejected, "host refuses a known id without its credential");
                    Wire.RequireEnd(response);
                }
            }
        }

        private static void RejectEnded(string invitation)
        {
            try
            {
                using (RelayTransport.Connect(invitation))
                    throw new InvalidOperationException("Ended invitation was accepted.");
            }
            catch (RelayTransportException error)
            {
                Check(error.Failure == RelayFailure.Ended && !error.Retryable, "old invitation stays closed while the next room is open");
            }
        }

        private static Member MemberById(Member[] members, Guid id)
        {
            return members.Single(member => member.Id == id);
        }

        private static bool IsPausedSnapshot(PlaybackState state)
        {
            return !state.Playing && state.Slot == 2 && state.Position == 21.5 && state.Rate == 1.5;
        }

        private static byte[] FixtureJpeg()
        {
            using (var bitmap = new Bitmap(200, 180))
            using (var buffer = new MemoryStream())
            {
                var random = new Random(25);
                for (int y = 0; y < bitmap.Height; y++)
                    for (int x = 0; x < bitmap.Width; x++)
                        bitmap.SetPixel(x, y, Color.FromArgb(random.Next(256), random.Next(256), random.Next(256)));
                bitmap.Save(buffer, ImageFormat.Jpeg);
                return buffer.ToArray();
            }
        }

        private static void Wait(Func<bool> ready, string label)
        {
            Check(SpinWait.SpinUntil(ready, 8000), label);
        }

        private static void Check(bool valid, string label)
        {
            if (!valid)
                throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }

        private sealed class AcceptedStreams
        {
            private readonly List<Stream> streams = new List<Stream>();

            public void Accept(Stream stream)
            {
                lock (streams)
                    streams.Add(stream);
                Host.AcceptRelay(stream);
            }

            public HostSession Host;

            public Stream At(int index)
            {
                lock (streams)
                    return streams[index];
            }

            public Stream Latest()
            {
                lock (streams)
                    return streams[streams.Count - 1];
            }
        }

        private sealed class Guest
        {
            private readonly string name;
            public GuestSession Session;
            public readonly ManualResetEventSlim HoldReconnect = new ManualResetEventSlim(true);
            public volatile EpisodePlaylist InitialPlaylist;
            public volatile Member[] Members;
            public volatile PlaybackState Playback;
            public volatile AlignmentSource Source;
            public volatile ComparisonFrame Frame;
            public volatile bool AlignmentComplete;
            public volatile bool PlaylistReply;
            public volatile string Finished;
            public volatile int AppliedPlaylists;
            public volatile int Reconnects;
            public volatile int Resumes;

            public Guest(string name) { this.name = name; }

            public void Start(string invitation)
            {
                Session = new GuestSession(null, null, Guid.NewGuid(), name, (s, playlist, members, state) =>
                {
                    Members = members;
                    Playback = state;
                    if (playlist != null)
                    {
                        InitialPlaylist = playlist;
                        AppliedPlaylists++;
                    }
                    else
                        Resumes++;
                }, (s, members) => Members = members, (s, state) => Playback = state, (s, l) => { },
                    (s, reason) => Finished = reason, (s, frame) => Frame = frame, (s, source) => Source = source,
                    (s, request, status) => AlignmentComplete = status == AlignmentStatus.Complete, (s, j, p) => PlaylistReply = true,
                    invitation, s =>
                    {
                        Reconnects++;
                        HoldReconnect.Wait();
                    });
                Session.Start();
            }

            public void Stop()
            {
                if (Session != null)
                    Session.Exit();
                HoldReconnect.Set();
            }
        }
    }
}
