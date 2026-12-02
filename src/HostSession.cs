using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TwinPlay
{
    internal sealed class HostSession
    {
        private const int MaxConnections = 2 * Room.Capacity;
        private static readonly byte[] Ended = Wire.Encode(Message.Ended);
        private readonly object gate = new object();
        private readonly Room room;
        private readonly TcpListener listener;
        private readonly RelayHostTransport relay;
        private readonly DirectRoomHost direct;
        private readonly HashSet<Peer> connections = new HashSet<Peer>();
        private readonly Dictionary<Guid, Peer> guests = new Dictionary<Guid, Peer>();
        private readonly Dictionary<Guid, ResumableMember> resumableMembers = new Dictionary<Guid, ResumableMember>();
        private readonly Action<HostSession, Member[]> changed;
        private readonly Action<HostSession, PlaybackState> playbackChanged;
        private readonly Action<HostSession, MemberLatency[]> latenciesChanged;
        private readonly Action<HostSession, AlignmentJob> alignmentRequested;
        private readonly Timer heartbeat;
        private AlignmentSource alignmentSource;
        private bool ended;

        public HostSession(IPAddress address, Guid id, string name, EpisodePlaylist initialEpisodes, PlaybackState initialPlayback,
            Action<HostSession, Member[]> changed,
            Action<HostSession, PlaybackState> playbackChanged, Action<HostSession, MemberLatency[]> latenciesChanged,
            Action<HostSession, AlignmentJob> alignmentRequested, RelayHostTransport relay = null, DirectRoomHost direct = null)
        {
            this.changed = changed;
            this.playbackChanged = playbackChanged;
            this.latenciesChanged = latenciesChanged;
            this.alignmentRequested = alignmentRequested;
            this.relay = relay;
            this.direct = direct;
            room = new Room(id, name, initialEpisodes, initialPlayback);
            if (relay == null)
            {
                listener = new TcpListener(address, Network.Port);
                listener.ExclusiveAddressUse = true;
                listener.Start();
                RoomLog.Write("HOST_LISTEN " + listener.LocalEndpoint);
            }
            else
                RoomLog.Write("HOST_RELAY_OPEN");
            RoomLog.Write("HOST_PLAYBACK open " + room.Playback.SnapshotAt(PlaybackState.Now));
            heartbeat = new Timer(SendHeartbeats, null, Network.HeartbeatInterval, Network.HeartbeatInterval);
            changed(this, MembersWithPaths());
            playbackChanged(this, room.Playback);
            if (listener != null)
                Network.StartWorker(Accept);
            if (direct != null)
                direct.Start(AcceptDirect);
        }

        public void AcceptRelay(Stream stream)
        {
            lock (gate)
            {
                if (ended || connections.Count >= MaxConnections)
                    stream.Dispose();
                else
                    StartPeer(new Peer(this, stream));
            }
        }

        private void AcceptDirect(TcpClient client, RoomPath path)
        {
            lock (gate)
            {
                if (ended || connections.Count >= MaxConnections)
                    client.Close();
                else
                    StartPeer(new Peer(this, client, (IPEndPoint)client.Client.RemoteEndPoint, path, secureDirect: true));
            }
        }

        private void Accept()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (SocketException) { return; }
                catch (InvalidOperationException) { return; }

                lock (gate)
                {
                    var endpoint = client.Client.RemoteEndPoint as IPEndPoint;
                    if (ended || endpoint == null || !Network.IsRadminAddress(endpoint.Address) ||
                        connections.Count >= MaxConnections)
                    {
                        client.Close();
                        continue;
                    }

                    StartPeer(new Peer(this, client, endpoint));
                }
            }
        }

        private void StartPeer(Peer peer)
        {
            connections.Add(peer);
            Network.StartWorker(peer.Read);
        }

        private Message? Admit(Peer peer, Guid id, string name, Guid credential, bool resume)
        {
            lock (gate)
            {
                if (ended)
                    return Message.Ended;
                var before = room.Playback;
                EpisodePlaylist playlist;
                bool returning = false;
                if (!peer.Resumable)
                {
                    playlist = room.HostPlaylistForJoin();
                    if (!room.Join(id, name, playlist))
                        return Message.Full;
                }
                else
                {
                    ResumableMember member;
                    if (resumableMembers.TryGetValue(id, out member))
                    {
                        if (!member.Authenticates(credential) || member.ExpiresAt <= PlaybackState.Now)
                            return Message.ResumeRejected;
                        playlist = member.InitialPlaylist;
                        member.ExpiresAt = double.PositiveInfinity;
                        member.Path = peer.Path;
                        room.SetReconnecting(id, false);
                        returning = true;
                    }
                    else
                    {
                        if (resume || credential == Guid.Empty)
                            return Message.ResumeRejected;
                        playlist = room.HostPlaylistForJoin();
                        if (!room.Join(id, name, playlist))
                            return Message.Full;
                        resumableMembers.Add(id, new ResumableMember(credential, playlist, peer.Path));
                    }
                }

                Peer previous;
                if (guests.TryGetValue(id, out previous))
                {
                    connections.Remove(previous);
                    previous.Cancel();
                }

                peer.Id = id;
                peer.JoinedAt = PlaybackState.Now;
                guests[id] = peer;
                RoomLog.Write((previous != null ? "HOST_REPLACE " : returning ? "HOST_REATTACH " : "HOST_JOIN ") + peer.Endpoint);
                RoomLog.Write("HOST_MEMBER_PATH path=" + peer.Path);
                peer.Queue(resume ? Wire.Encode(Message.RelayResumed) : Wire.Encode(Message.JoinedPlaylist, playlist.Write));
                PublishRoster();
                if (room.Playback != before)
                    PublishPlayback(PlaybackSnapshot(), "availability");
                else
                    peer.Queue(Wire.Playback(PlaybackSnapshot()));
                if (alignmentSource != null)
                    peer.Queue(Wire.Encode(Message.AlignmentSource, alignmentSource.Write));
                peer.QueuePing(peer.JoinedAt, Wire.Encode(Message.Ping, output => output.Write(peer.JoinedAt)));
                if (resume)
                    RoomLog.Write(peer.HasPaths ? "HOST_MEMBER_RESUMED path=" + peer.Path : "HOST_RELAY_RESUMED");
                Network.StartWorker(peer.Write);
                return null;
            }
        }

        private void Detach(Peer peer, bool explicitLeave = false)
        {
            lock (gate)
            {
                connections.Remove(peer);
                peer.Cancel();
                Peer current;
                if (!ended && guests.TryGetValue(peer.Id, out current) && current == peer)
                {
                    guests.Remove(peer.Id);
                    var before = room.Playback;
                    if (peer.Resumable && !explicitLeave)
                    {
                        resumableMembers[peer.Id].ExpiresAt = PlaybackState.Now + Network.RelayMemberGraceSeconds;
                        room.SetReconnecting(peer.Id, true);
                        RoomLog.Write(peer.HasPaths ? "HOST_MEMBER_RECONNECTING path=" + peer.Path : "HOST_RELAY_MEMBER_RECONNECTING");
                    }
                    else
                    {
                        resumableMembers.Remove(peer.Id);
                        room.Leave(peer.Id);
                        RoomLog.Write("HOST_LEFT " + peer.Endpoint);
                    }
                    PublishRoster();
                    if (room.Playback != before)
                        PublishPlayback(PlaybackSnapshot(), "availability");
                }
            }
        }

        private Member[] MembersWithPaths()
        {
            return room.Snapshot().Select(member =>
            {
                if (member.IsHost)
                    return member.WithPath(RoomPath.Host);
                ResumableMember prior;
                return member.WithPath(resumableMembers.TryGetValue(member.Id, out prior) ? prior.Path : RoomPath.Radmin);
            }).ToArray();
        }

        // The lock orders room mutations and queued broadcasts. Socket writes run in each peer's writer.
        private void PublishRoster()
        {
            var members = MembersWithPaths();
            byte[] paths = null;
            byte[] legacy = null;
            foreach (var peer in guests.Values)
            {
                if (peer.HasPaths)
                    peer.Queue(paths ?? (paths = Wire.Roster(members, withPath: true)));
                else
                    peer.Queue(legacy ?? (legacy = Wire.Roster(members, relay: peer.Resumable)));
            }
            RoomLog.Write("HOST_ROSTER members=" + members.Length);
            changed(this, members);
        }

        private void SendHeartbeats(object ignored)
        {
            lock (gate)
            {
                if (ended)
                    return;
                ExpireMembers(PlaybackState.Now);
                if (guests.Count == 0)
                    return;
                var state = PlaybackSnapshot();
                var packet = Wire.Playback(state);
                var now = state.Anchor;
                var latencies = guests.Values.Select(peer => peer.LatencyAt(now)).ToArray();
                var latencyPacket = Wire.Latencies(latencies);
                var ping = Wire.Encode(Message.Ping, output => output.Write(now));
                foreach (var peer in guests.Values)
                {
                    peer.Queue(packet);
                    peer.Queue(latencyPacket);
                    peer.QueuePing(now, ping);
                }
                RoomLog.Write("HOST_SYNC " + state);
                latenciesChanged(this, latencies);
            }
        }

        private void ExpireMembers(double now)
        {
            var expired = resumableMembers.Where(entry => entry.Value.ExpiresAt <= now).Select(entry => entry.Key).ToArray();
            if (expired.Length == 0)
                return;
            var before = room.Playback;
            foreach (var id in expired)
            {
                resumableMembers.Remove(id);
                room.Leave(id);
            }
            PublishRoster();
            if (room.Playback != before)
                PublishPlayback(PlaybackSnapshot(), "availability");
        }

        private void ReceivePong(Peer peer, double sent)
        {
            var now = PlaybackState.Now;
            lock (gate)
            {
                Peer current;
                if (!ended && guests.TryGetValue(peer.Id, out current) && current == peer)
                    peer.AcceptPong(sent, now);
            }
        }

        private PlaybackState PlaybackSnapshot()
        {
            return room.Playback.SnapshotAt(PlaybackState.Now);
        }

        public void SetPlaybackPermission(Guid id, bool allowed)
        {
            lock (gate)
            {
                if (ended || !room.SetPlaybackPermission(id, allowed))
                    return;
                Peer peer;
                RoomLog.Write("HOST_PERMISSION peer=" + (guests.TryGetValue(id, out peer) ? peer.Endpoint : "reconnecting") +
                    " allowed=" + allowed);
                PublishRoster();
            }
        }

        public void RequestPlayback(PlaybackAction action, double value, long episodeRun)
        {
            lock (gate)
                ApplyPlayback(room.HostId, action, value, episodeRun, "host");
        }

        private bool IsCurrent(Peer peer)
        {
            Peer current;
            return !ended && guests.TryGetValue(peer.Id, out current) && current == peer;
        }

        private void ApplyPlayback(Guid id, PlaybackAction action, double value, long episodeRun, string actor)
        {
            int previousSlot = room.Playback.Slot;
            if (ended || !room.ApplyPlayback(id, action, value, episodeRun))
                return;
            PublishPlayback(room.Playback, actor + " " + action);
            if (previousSlot != room.Playback.Slot)
                PublishRoster();
        }

        public void UpdatePlaylist(EpisodePlaylist episodes)
        {
            lock (gate)
                if (!ended)
                    UpdatePlaylist(room.HostId, episodes);
        }

        private void UpdatePlaylist(Guid id, EpisodePlaylist episodes)
        {
            var before = room.Playback;
            bool summaryChanged = room.UpdatePlaylist(id, episodes);
            if (room.Playback != before)
                PublishPlayback(PlaybackSnapshot(), "availability");
            if (summaryChanged)
                PublishRoster();
        }

        public EpisodePlaylist CopyPlaylist(Guid donor)
        {
            lock (gate)
                return ended ? null : room.SharedPlaylist(room.HostId, donor);
        }

        public void ReportVideoEnd(long timeline)
        {
            lock (gate)
                if (!ended)
                    ReportVideoEnd(room.HostId, timeline, "host");
        }

        private void ReportVideoEnd(Guid id, long timeline, string actor)
        {
            var advanced = room.ReportVideoEnd(id, timeline);
            RoomLog.Write("HOST_VIDEO_ENDED " + actor + " timeline=" + timeline + " advanced=" + advanced);
            if (advanced)
            {
                PublishPlayback(room.Playback, actor + " AutoAdvance");
                PublishRoster();
            }
        }

        private void PublishPlayback(PlaybackState state, string reason)
        {
            var packet = Wire.Playback(state);
            foreach (var peer in guests.Values)
                peer.Queue(packet);
            if (alignmentSource != null && !alignmentSource.Matches(state))
            {
                alignmentSource = null;
                foreach (var peer in guests.Values)
                    peer.StopAlignment();
            }
            RoomLog.Write("HOST_PLAYBACK " + reason + " " + state);
            playbackChanged(this, state);
        }

        public void SetAlignmentSource(AlignmentSource source)
        {
            lock (gate)
            {
                if (ended || !source.Matches(room.Playback) || source.SameAs(alignmentSource))
                    return;
                alignmentSource = source;
                var packet = Wire.Encode(Message.AlignmentSource, source.Write);
                foreach (var peer in guests.Values)
                {
                    peer.StopAlignment();
                    peer.Queue(packet);
                }
            }
        }

        private void BeginAlignment(Peer peer, AlignmentRequest request)
        {
            lock (gate)
            {
                if (!IsCurrent(peer))
                    return;
                peer.StopAlignment();
                var now = PlaybackState.Now;
                if (!request.Source.Matches(room.Playback) || !request.Source.SameAs(alignmentSource))
                    peer.Queue(AlignmentResult(request.Id, AlignmentStatus.Stale));
                else if (now < peer.NextAlignment)
                    peer.Queue(AlignmentResult(request.Id, AlignmentStatus.Busy));
                else
                {
                    peer.NextAlignment = now + 0.25;
                    var job = new AlignmentJob(peer.Id, request);
                    peer.Alignment = job;
                    RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                        "HOST_ALIGNMENT_REQUEST id={0:N} member={1:N} slot={2}",
                        request.Id, peer.Id, request.Source.Slot));
                    alignmentRequested(this, job);
                }
            }
        }

        public bool SendAlignment(AlignmentJob job, ComparisonFrame frame, AlignmentStatus status)
        {
            var result = AlignmentResult(job.Request.Id, status);
            var packets = frame == null ? new[] { new[] { result } } : new[] { frame.Encode(), new[] { result } };
            lock (gate)
            {
                Peer peer;
                if (ended || !guests.TryGetValue(job.Member, out peer) || peer.Alignment != job)
                    return false;
                if (!peer.QueueImages(packets))
                    return false;
                return true;
            }
        }

        private static byte[] AlignmentResult(Guid id, AlignmentStatus status)
        {
            return Wire.Encode(Message.AlignmentStatus, output =>
            {
                output.Write(id.ToByteArray());
                output.Write((byte)status);
            });
        }

        public void End()
        {
            Peer[] notified;
            lock (gate)
            {
                if (ended)
                    return;
                ended = true;
                if (listener != null)
                    listener.Stop();
                heartbeat.Dispose();
                notified = guests.Values.ToArray();
                foreach (var peer in connections)
                {
                    if (peer.Id == Guid.Empty)
                        peer.Cancel();
                    else
                        peer.Finish(Ended);
                }
                guests.Clear();
                resumableMembers.Clear();
            }

            var timer = Stopwatch.StartNew();
            foreach (var peer in notified)
            {
                int remaining = Math.Max(0, Network.WriteTimeout + 500 - (int)timer.ElapsedMilliseconds);
                if (!peer.WriterDone.Wait(remaining))
                    peer.Cancel();
            }
            if (direct != null)
                direct.Dispose();
            if (relay != null)
                relay.Dispose();
            RoomLog.Write("HOST_ENDED");
        }

        private sealed class ResumableMember
        {
            private readonly byte[] credential;
            public readonly EpisodePlaylist InitialPlaylist;
            public RoomPath Path;
            public double ExpiresAt = double.PositiveInfinity;

            public ResumableMember(Guid credential, EpisodePlaylist initialPlaylist, RoomPath path)
            {
                this.credential = credential.ToByteArray();
                InitialPlaylist = initialPlaylist;
                Path = path;
            }

            public bool Authenticates(Guid candidate)
            {
                var bytes = candidate.ToByteArray();
                int difference = 0;
                for (int i = 0; i < bytes.Length; i++)
                    difference |= credential[i] ^ bytes[i];
                return difference == 0;
            }
        }

        private sealed class Peer
        {
            private readonly HostSession host;
            private readonly TcpClient client;
            private readonly bool secureDirect;
            private readonly RoomOutbox outgoing = new RoomOutbox();
            private Stream stream;
            private int cancelled;
            private double? pingSent;
            private double? lastPong;
            private int roundTrip = MemberLatency.Measuring;
            public double NextAlignment;
            public AlignmentJob Alignment;
            public readonly string Endpoint;
            public readonly RoomPath Path;
            public bool HasPaths { get; private set; }
            public bool Resumable { get { return secureDirect || client == null; } }
            public readonly ManualResetEventSlim WriterDone = new ManualResetEventSlim();
            public Guid Id;
            public double JoinedAt;

            public Peer(HostSession host, TcpClient client, IPEndPoint endpoint, RoomPath path = RoomPath.Radmin, bool secureDirect = false)
            {
                this.host = host;
                this.client = client;
                this.secureDirect = secureDirect;
                Path = path;
                Endpoint = endpoint.ToString();
            }

            public Peer(HostSession host, Stream stream)
            {
                this.host = host;
                this.stream = stream;
                Path = RoomPath.Relay;
                Endpoint = "relay";
            }

            public void Queue(byte[] packet)
            {
                if (!outgoing.QueueControl(packet))
                    Cancel();
            }

            public bool QueueImages(byte[][][] packets)
            {
                return outgoing.QueueImages(packets);
            }

            public void StopAlignment()
            {
                var old = Alignment;
                Alignment = null;
                outgoing.ClearImages();
                if (old != null)
                    old.Cancel();
            }

            public void QueuePing(double sent, byte[] packet)
            {
                pingSent = sent;
                Queue(packet);
            }

            public void AcceptPong(double sent, double now)
            {
                if (pingSent != sent)
                    return;
                pingSent = null;
                var milliseconds = (now - sent) * 1000;
                if (milliseconds < 0 || milliseconds > Network.ReadTimeout)
                    return;
                lastPong = now;
                roundTrip = (int)Math.Round(milliseconds);
            }

            public MemberLatency LatencyAt(double now)
            {
                var status = now - (lastPong ?? JoinedAt) >= Network.LatencyWaitSeconds ? MemberLatency.Waiting : roundTrip;
                return new MemberLatency(Id, status);
            }

            public void Finish(byte[] packet)
            {
                StopAlignment();
                Queue(packet);
                outgoing.Complete();
            }

            public void Cancel()
            {
                if (Interlocked.Exchange(ref cancelled, 1) != 0)
                    return;
                StopAlignment();
                if (client != null)
                    client.Close();
                if (stream != null)
                    stream.Dispose();
                outgoing.Complete();
            }

            public void Read()
            {
                try
                {
                    if (client != null)
                    {
                        Network.Configure(client);
                        var opened = secureDirect ? host.direct.Authenticate(client) : client.GetStream();
                        stream = opened;
                        if (Volatile.Read(ref cancelled) != 0)
                        {
                            opened.Dispose();
                            return;
                        }
                    }
                    Network.SetStreamTimeouts(stream, Network.HandshakeTimeout);
                    using (var hello = Wire.Read(stream))
                    {
                        var message = (Message)hello.ReadByte();
                        HasPaths = message == Message.RoomHello && Resumable;
                        if (!HasPaths && (secureDirect || message != (Resumable ? Message.RelayHello : Message.Hello)))
                            throw new InvalidDataException("Hello required.");
                        if (!Wire.IsCompatible(hello))
                        {
                            WritePacket(Wire.Encode(Message.Incompatible));
                            return;
                        }
                        var id = Wire.ReadId(hello);
                        var name = Member.ValidateName(hello.ReadString());
                        var credential = Resumable ? Wire.ReadId(hello) : Guid.Empty;
                        bool resume = Resumable && hello.ReadBoolean();
                        Wire.RequireEnd(hello);
                        var rejection = host.Admit(this, id, name, credential, resume);
                        if (rejection.HasValue)
                        {
                            WritePacket(Wire.Encode(rejection.Value));
                            return;
                        }
                    }

                    Network.SetStreamTimeouts(stream, Network.ReadTimeout);
                    while (true)
                    {
                        using (var input = Wire.Read(stream))
                        {
                            var message = (Message)input.ReadByte();
                            if (message == Message.PlaybackRequest)
                            {
                                double value;
                                long episodeRun;
                                var action = Wire.ReadPlaybackRequest(input, out value, out episodeRun);
                                lock (host.gate)
                                    if (host.IsCurrent(this))
                                        host.ApplyPlayback(Id, action, value, episodeRun, Endpoint);
                                continue;
                            }
                            if (message == Message.EpisodePlaylist)
                            {
                                var episodes = EpisodePlaylist.Read(input);
                                Wire.RequireEnd(input);
                                lock (host.gate)
                                    if (host.IsCurrent(this))
                                        host.UpdatePlaylist(Id, episodes);
                                continue;
                            }
                            if (message == Message.PlaylistRequest)
                            {
                                var request = Wire.ReadId(input);
                                var donor = Wire.ReadId(input);
                                Wire.RequireEnd(input);
                                if (request == Guid.Empty || donor == Guid.Empty)
                                    throw new InvalidDataException("Invalid playlist request.");
                                lock (host.gate)
                                    if (host.IsCurrent(this))
                                        Queue(Wire.PlaylistReply(request, host.room.SharedPlaylist(Id, donor)));
                                continue;
                            }
                            if (message == Message.VideoEnded)
                            {
                                long timeline = Wire.ReadSequence(input);
                                Wire.RequireEnd(input);
                                lock (host.gate)
                                    if (host.IsCurrent(this))
                                        host.ReportVideoEnd(Id, timeline, Endpoint);
                                continue;
                            }
                            if (message == Message.ClockRequest)
                            {
                                var sent = Wire.ReadClock(input);
                                Wire.RequireEnd(input);
                                lock (host.gate)
                                {
                                    if (!host.ended && !outgoing.IsCompleted)
                                        Queue(Wire.Encode(Message.ClockReply, output =>
                                        {
                                            output.Write(sent);
                                            output.Write(PlaybackState.Now);
                                        }));
                                }
                                continue;
                            }
                            if (message == Message.Pong)
                            {
                                var sent = Wire.ReadClock(input);
                                Wire.RequireEnd(input);
                                host.ReceivePong(this, sent);
                                continue;
                            }
                            if (message == Message.AlignmentRequest)
                            {
                                host.BeginAlignment(this, AlignmentRequest.Read(input));
                                continue;
                            }
                            if (message == Message.AlignmentCancel)
                            {
                                var id = Wire.ReadId(input);
                                Wire.RequireEnd(input);
                                lock (host.gate)
                                    if (host.IsCurrent(this) && Alignment != null && Alignment.Request.Id == id)
                                        StopAlignment();
                                continue;
                            }
                            Wire.RequireEnd(input);
                            if (message == Message.Leave)
                            {
                                host.Detach(this, explicitLeave: true);
                                return;
                            }
                            throw new InvalidDataException("Unexpected guest message.");
                        }
                    }
                }
                catch (Exception error)
                {
                    if (!DirectRoomHost.IsDirectError(error))
                        throw;
                }
                finally
                {
                    host.Detach(this);
                }
            }

            public void Write()
            {
                try
                {
                    for (var packet = outgoing.Take(); packet != null; packet = outgoing.Take())
                        WritePacket(packet);
                    if (Volatile.Read(ref cancelled) == 0)
                    {
                        if (client != null)
                            client.Client.Shutdown(SocketShutdown.Send);
                        RoomLog.Write("HOST_SENT_ENDED " + Endpoint);
                    }
                }
                catch (Exception error)
                {
                    if (!Network.IsConnectionError(error))
                        throw;
                }
                finally
                {
                    host.Detach(this);
                    WriterDone.Set();
                }
            }

            private void WritePacket(byte[] packet)
            {
                stream.Write(packet, 0, packet.Length);
            }
        }
    }
}
