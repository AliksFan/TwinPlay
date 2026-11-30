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
        private readonly HashSet<Peer> connections = new HashSet<Peer>();
        private readonly Dictionary<Guid, Peer> guests = new Dictionary<Guid, Peer>();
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
            Action<HostSession, AlignmentJob> alignmentRequested)
        {
            this.changed = changed;
            this.playbackChanged = playbackChanged;
            this.latenciesChanged = latenciesChanged;
            this.alignmentRequested = alignmentRequested;
            room = new Room(id, name, initialEpisodes, initialPlayback);
            listener = new TcpListener(address, Network.Port);
            listener.ExclusiveAddressUse = true;
            listener.Start();
            RoomLog.Write("HOST_LISTEN " + listener.LocalEndpoint);
            RoomLog.Write("HOST_PLAYBACK open " + room.Playback.SnapshotAt(PlaybackState.Now));
            heartbeat = new Timer(SendHeartbeats, null, Network.HeartbeatInterval, Network.HeartbeatInterval);
            changed(this, room.Snapshot());
            playbackChanged(this, room.Playback);
            Network.StartWorker(Accept);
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

                    var peer = new Peer(this, client, endpoint);
                    connections.Add(peer);
                    Network.StartWorker(peer.Read);
                }
            }
        }

        private Message? Admit(Peer peer, Guid id, string name, EpisodePlaylist episodes)
        {
            lock (gate)
            {
                if (ended)
                    return Message.Ended;
                var before = room.Playback;
                if (!room.Join(id, name, episodes))
                    return Message.Full;

                Peer previous;
                if (guests.TryGetValue(id, out previous))
                {
                    connections.Remove(previous);
                    previous.Cancel();
                }

                peer.Id = id;
                peer.JoinedAt = PlaybackState.Now;
                guests[id] = peer;
                Network.StartWorker(peer.Write);
                RoomLog.Write((previous == null ? "HOST_JOIN " : "HOST_REPLACE ") + peer.Endpoint);
                PublishRoster();
                if (room.Playback != before)
                    PublishPlayback(PlaybackSnapshot(), "availability");
                else
                    peer.Queue(Wire.Playback(PlaybackSnapshot()));
                if (alignmentSource != null)
                    peer.Queue(Wire.Encode(Message.AlignmentSource, alignmentSource.Write));
                peer.QueuePing(peer.JoinedAt, Wire.Encode(Message.Ping, output => output.Write(peer.JoinedAt)));
                return null;
            }
        }

        private void Detach(Peer peer)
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
                    room.Leave(peer.Id);
                    RoomLog.Write("HOST_LEFT " + peer.Endpoint);
                    PublishRoster();
                    if (room.Playback != before)
                        PublishPlayback(PlaybackSnapshot(), "availability");
                }
            }
        }

        // The lock orders room mutations and queued broadcasts. Socket writes run in each peer's writer.
        private void PublishRoster()
        {
            var members = room.Snapshot();
            var packet = Wire.Roster(members);
            foreach (var peer in guests.Values)
                peer.Queue(packet);
            RoomLog.Write("HOST_ROSTER members=" + members.Length);
            changed(this, members);
        }

        private void SendHeartbeats(object ignored)
        {
            lock (gate)
            {
                if (ended || guests.Count == 0)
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
                RoomLog.Write("HOST_PERMISSION peer=" + guests[id].Endpoint + " allowed=" + allowed);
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
                        "HOST_ALIGNMENT_REQUEST id={0:N} member={1:N} slot={2} center={3:F3}",
                        request.Id, peer.Id, request.Source.Slot, request.Center));
                    alignmentRequested(this, job);
                }
            }
        }

        public bool SendAlignment(AlignmentJob job, IEnumerable<ComparisonFrame> frames, AlignmentStatus status)
        {
            var packets = frames.Select(frame => frame.Encode()).Concat(new[]
            {
                new[] { AlignmentResult(job.Request.Id, status) }
            }).ToArray();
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
            }

            var timer = Stopwatch.StartNew();
            foreach (var peer in notified)
            {
                int remaining = Math.Max(0, Network.WriteTimeout + 500 - (int)timer.ElapsedMilliseconds);
                if (!peer.WriterDone.Wait(remaining))
                    peer.Cancel();
            }
            RoomLog.Write("HOST_ENDED");
        }

        private sealed class Peer
        {
            private readonly HostSession host;
            private readonly TcpClient client;
            private readonly RoomOutbox outgoing = new RoomOutbox();
            private NetworkStream stream;
            private int cancelled;
            private double? pingSent;
            private double? lastPong;
            private int roundTrip = MemberLatency.Measuring;
            public double NextAlignment;
            public AlignmentJob Alignment;
            public readonly IPEndPoint Endpoint;
            public readonly ManualResetEventSlim WriterDone = new ManualResetEventSlim();
            public Guid Id;
            public double JoinedAt;

            public Peer(HostSession host, TcpClient client, IPEndPoint endpoint)
            {
                this.host = host;
                this.client = client;
                Endpoint = endpoint;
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
                client.Close();
                outgoing.Complete();
            }

            public void Read()
            {
                try
                {
                    Network.Configure(client);
                    stream = client.GetStream();
                    using (var hello = Wire.Read(stream))
                    {
                        if ((Message)hello.ReadByte() != Message.Hello)
                            throw new InvalidDataException("Hello required.");
                        if (!Wire.IsCompatible(hello))
                        {
                            WritePacket(Wire.Encode(Message.Incompatible));
                            return;
                        }
                        var id = Wire.ReadId(hello);
                        var name = Member.ValidateName(hello.ReadString());
                        Wire.RequireEnd(hello);
                        // Keep the initial hello small so older packages can return their version notice.
                        WritePacket(Wire.Encode(Message.PlaylistReady));
                        EpisodePlaylist episodes;
                        using (var initial = Wire.Read(stream))
                        {
                            if ((Message)initial.ReadByte() != Message.EpisodePlaylist)
                                throw new InvalidDataException("Initial playlist required.");
                            episodes = EpisodePlaylist.Read(initial);
                            Wire.RequireEnd(initial);
                        }
                        var rejection = host.Admit(this, id, name, episodes);
                        if (rejection.HasValue)
                        {
                            WritePacket(Wire.Encode(rejection.Value));
                            return;
                        }
                    }

                    client.ReceiveTimeout = Network.ReadTimeout;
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
                                        host.ApplyPlayback(Id, action, value, episodeRun, Endpoint.ToString());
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
                                        host.ReportVideoEnd(Id, timeline, Endpoint.ToString());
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
                                return;
                            throw new InvalidDataException("Unexpected guest message.");
                        }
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
