using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TwinPlay
{
    internal sealed class GuestSession
    {
        private static readonly byte[] Leave = Wire.Encode(Message.Leave);
        private readonly object sendGate = new object();
        private readonly IPEndPoint destination;
        private readonly IPAddress source;
        private readonly Guid id;
        private readonly string name;
        private readonly Action<GuestSession, EpisodePlaylist, Member[], PlaybackState> admitted;
        private readonly Action<GuestSession, Member[]> changed;
        private readonly Action<GuestSession, PlaybackState> playbackChanged;
        private readonly Action<GuestSession, MemberLatency[]> latenciesChanged;
        private readonly Action<GuestSession, string> finished;
        private readonly Action<GuestSession, ComparisonFrame> frameReceived;
        private readonly Action<GuestSession, AlignmentSource> alignmentSourceChanged;
        private readonly Action<GuestSession, Guid, AlignmentStatus> alignmentStatusChanged;
        private readonly Action<GuestSession, Guid, EpisodePlaylist> playlistReceived;
        private readonly TcpClient client;
        private readonly RoomOutbox requests = new RoomOutbox();
        private readonly ComparisonReader comparisons = new ComparisonReader();
        private readonly Queue<ClockSample> clockSamples = new Queue<ClockSample>();
        private NetworkStream stream;
        private PlaybackState hostPlayback;
        private double clockSent;
        private double? localMinusHost;
        private bool joined;
        private int stopping;

        public GuestSession(IPAddress source, IPAddress host, Guid id, string name,
            Action<GuestSession, EpisodePlaylist, Member[], PlaybackState> admitted,
            Action<GuestSession, Member[]> changed, Action<GuestSession, PlaybackState> playbackChanged,
            Action<GuestSession, MemberLatency[]> latenciesChanged,
            Action<GuestSession, string> finished, Action<GuestSession, ComparisonFrame> frameReceived,
            Action<GuestSession, AlignmentSource> alignmentSourceChanged,
            Action<GuestSession, Guid, AlignmentStatus> alignmentStatusChanged,
            Action<GuestSession, Guid, EpisodePlaylist> playlistReceived)
        {
            this.source = source;
            destination = new IPEndPoint(host, Network.Port);
            this.id = id;
            this.name = name;
            this.admitted = admitted;
            this.changed = changed;
            this.playbackChanged = playbackChanged;
            this.latenciesChanged = latenciesChanged;
            this.finished = finished;
            this.frameReceived = frameReceived;
            this.alignmentSourceChanged = alignmentSourceChanged;
            this.alignmentStatusChanged = alignmentStatusChanged;
            this.playlistReceived = playlistReceived;
            client = new TcpClient(AddressFamily.InterNetwork);
        }

        public void Start()
        {
            Network.StartWorker(Run);
        }

        private void Run()
        {
            string result = "连接失败。请确认房主已开房，两台电脑已加入同一个 Radmin 私网。";
            try
            {
                client.Client.Bind(new IPEndPoint(source, 0));
                Network.Configure(client);
                var pending = client.BeginConnect(destination.Address, destination.Port, null, null);
                using (var complete = pending.AsyncWaitHandle)
                {
                    if (!complete.WaitOne(Network.HandshakeTimeout))
                        throw new SocketException((int)SocketError.TimedOut);
                    client.EndConnect(pending);
                }

                RoomLog.Write("GUEST_CONNECTED " + client.Client.LocalEndPoint + " -> " + client.Client.RemoteEndPoint);
                stream = client.GetStream();
                Send(Wire.Hello(id, name));
                var rejection = ReadAdmission();
                if (rejection != null)
                {
                    result = rejection;
                    return;
                }
                while (true)
                {
                    using (var input = Wire.Read(stream))
                    {
                        var message = (Message)input.ReadByte();
                        if (message == Message.Roster)
                        {
                            var members = Wire.ReadRoster(input, id);
                            RoomLog.Write("GUEST_ROSTER members=" + members.Length);
                            changed(this, members);
                            continue;
                        }
                        if (message == Message.PlaybackState)
                        {
                            var next = Wire.ReadPlayback(input);
                            if (next.Revision < hostPlayback.Revision ||
                                (next.Revision == hostPlayback.Revision && next.Anchor <= hostPlayback.Anchor))
                                continue;
                            bool refreshed = next.Revision == hostPlayback.Revision;
                            hostPlayback = next;
                            RoomLog.Write((refreshed ? "GUEST_SYNC " : "GUEST_PLAYBACK ") + hostPlayback);
                            PublishPlayback(PlaybackState.Now);
                            continue;
                        }
                        if (message == Message.ClockReply)
                        {
                            ReadClockReply(input);
                            continue;
                        }
                        if (message == Message.MemberLatencies)
                        {
                            latenciesChanged(this, Wire.ReadLatencies(input));
                            continue;
                        }
                        if (message == Message.PlaylistReply)
                        {
                            var request = Wire.ReadId(input);
                            var playlist = input.ReadBoolean() ? EpisodePlaylist.Read(input, copying: true) : null;
                            Wire.RequireEnd(input);
                            if (request == Guid.Empty)
                                throw new InvalidDataException("Invalid playlist reply.");
                            playlistReceived(this, request, playlist);
                            continue;
                        }
                        if (message == Message.Ping)
                        {
                            var sent = Wire.ReadClock(input);
                            Wire.RequireEnd(input);
                            Send(Wire.Encode(Message.Pong, output => output.Write(sent)));
                            SendClockRequest();
                            continue;
                        }
                        if (message == Message.ComparisonHeader || message == Message.ComparisonChunk)
                        {
                            var frame = comparisons.Read(message, input);
                            if (frame != null)
                                frameReceived(this, frame);
                            continue;
                        }
                        if (message == Message.AlignmentSource)
                        {
                            var alignmentSource = AlignmentSource.Read(input);
                            Wire.RequireEnd(input);
                            if (alignmentSource.Matches(hostPlayback))
                                alignmentSourceChanged(this, alignmentSource);
                            continue;
                        }
                        if (message == Message.AlignmentStatus)
                        {
                            var request = Wire.ReadId(input);
                            var status = (AlignmentStatus)input.ReadByte();
                            Wire.RequireEnd(input);
                            if (request == Guid.Empty || status < AlignmentStatus.Complete || status > AlignmentStatus.Busy)
                                throw new InvalidDataException("Invalid alignment status.");
                            RoomLog.Write("GUEST_ALIGNMENT_WIRE id=" + request.ToString("N") + " status=" + status);
                            alignmentStatusChanged(this, request, status);
                            continue;
                        }

                        if (message != Message.Ended)
                            throw new InvalidDataException("Unexpected host message.");
                        Wire.RequireEnd(input);
                        result = "房主已结束房间。";
                        RoomLog.Write("GUEST_ROOM_ENDED");
                        return;
                    }
                }
            }
            catch (Exception error)
            {
                if (!Network.IsConnectionError(error))
                    throw;
                if (joined)
                    result = "与房主的连接已中断。可在房主仍开房时重新加入。";
                RoomLog.Write("GUEST_CONNECTION_STOP " + error.GetType().Name + ": " + error.Message);
            }
            finally
            {
                requests.Complete();
                client.Close();
                if (Volatile.Read(ref stopping) == 0)
                    finished(this, result);
            }
        }

        private string ReadAdmission()
        {
            EpisodePlaylist playlist;
            using (var input = Wire.Read(stream))
            {
                var message = (Message)input.ReadByte();
                if (message != Message.JoinedPlaylist)
                {
                    Wire.RequireEnd(input);
                    switch (message)
                    {
                        case Message.Ended: return "房主已结束房间。";
                        case Message.Full: return "房间已满。";
                        case Message.Incompatible: return "两端的 TwinPlay 版本不匹配。请使用同一个试用版本。";
                        default: throw new InvalidDataException("Admission playlist required.");
                    }
                }
                playlist = EpisodePlaylist.ReadPublic(input);
                Wire.RequireEnd(input);
            }
            Member[] members;
            using (var input = Wire.Read(stream))
            {
                if ((Message)input.ReadByte() != Message.Roster)
                    throw new InvalidDataException("Initial roster required.");
                members = Wire.ReadRoster(input, id);
            }
            using (var input = Wire.Read(stream))
            {
                if ((Message)input.ReadByte() != Message.PlaybackState)
                    throw new InvalidDataException("Initial playback state required.");
                hostPlayback = Wire.ReadPlayback(input);
            }

            client.ReceiveTimeout = Network.ReadTimeout;
            lock (sendGate)
                joined = true;
            Network.StartWorker(WriteRequests);
            RoomLog.Write("GUEST_ROSTER members=" + members.Length);
            RoomLog.Write("GUEST_PLAYBACK " + hostPlayback);
            admitted(this, playlist, members, hostPlayback.AtLocalAnchor(PlaybackState.Now));
            return null;
        }

        private void SendClockRequest()
        {
            clockSent = PlaybackState.Now;
            Send(Wire.Encode(Message.ClockRequest, output => output.Write(clockSent)));
        }

        private void ReadClockReply(BinaryReader input)
        {
            double received = PlaybackState.Now;
            double sent = Wire.ReadClock(input);
            double hostTime = Wire.ReadClock(input);
            Wire.RequireEnd(input);
            if (sent != clockSent)
                return;
            var roundTrip = received - sent;
            clockSamples.Enqueue(new ClockSample(roundTrip, sent + roundTrip / 2 - hostTime));
            if (clockSamples.Count > 6)
                clockSamples.Dequeue();
            var best = clockSamples.OrderBy(sample => sample.RoundTrip).First();
            bool first = !localMinusHost.HasValue;
            localMinusHost = best.LocalMinusHost;
            if (first)
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "GUEST_CLOCK roundTripMs={0:F1} localMinusHostSeconds={1:F6}", roundTrip * 1000, best.LocalMinusHost));
            if (hostPlayback != null && hostPlayback.Playing)
                PublishPlayback(received);
        }

        private void PublishPlayback(double receiveTime)
        {
            var anchor = localMinusHost.HasValue ? hostPlayback.Anchor + localMinusHost.Value : receiveTime;
            playbackChanged(this, hostPlayback.AtLocalAnchor(anchor));
        }

        public void RequestPlayback(PlaybackAction action, double value, long episodeRun)
        {
            QueueRequest(Wire.PlaybackRequest(action, value, episodeRun));
        }

        public void UpdatePlaylist(EpisodePlaylist episodes)
        {
            QueueRequest(Wire.Playlist(episodes));
        }

        public void RequestPlaylist(Guid request, Guid donor)
        {
            QueueRequest(Wire.PlaylistRequest(request, donor));
        }

        public void ReportVideoEnd(long timeline)
        {
            QueueRequest(Wire.VideoEnded(timeline));
        }

        public void RequestAlignment(AlignmentRequest request)
        {
            QueueRequest(request.Encode());
        }

        public void CancelAlignment(Guid request)
        {
            QueueRequest(Wire.Encode(Message.AlignmentCancel, output => output.Write(request.ToByteArray())));
        }

        private void QueueRequest(byte[] packet)
        {
            if (!requests.QueueControl(packet))
            {
                RoomLog.Write("GUEST_REQUEST_QUEUE_FULL");
                client.Close();
            }
        }

        private void WriteRequests()
        {
            try
            {
                for (var packet = requests.Take(); packet != null; packet = requests.Take())
                {
                    lock (sendGate)
                    {
                        if (Volatile.Read(ref stopping) != 0)
                            return;
                        stream.Write(packet, 0, packet.Length);
                    }
                }
            }
            catch (Exception error)
            {
                if (!Network.IsConnectionError(error))
                    throw;
                client.Close();
            }
        }

        private struct ClockSample
        {
            public readonly double RoundTrip;
            public readonly double LocalMinusHost;

            public ClockSample(double roundTrip, double localMinusHost)
            {
                RoundTrip = roundTrip;
                LocalMinusHost = localMinusHost;
            }
        }

        private void Send(byte[] packet)
        {
            lock (sendGate)
                stream.Write(packet, 0, packet.Length);
        }

        public void Exit()
        {
            Interlocked.Exchange(ref stopping, 1);
            requests.Complete();
            lock (sendGate)
            {
                try
                {
                    if (joined)
                    {
                        stream.Write(Leave, 0, Leave.Length);
                        client.Client.Shutdown(SocketShutdown.Send);
                        RoomLog.Write("GUEST_SENT_LEAVE");
                    }
                }
                catch (Exception error)
                {
                    if (!Network.IsConnectionError(error))
                        throw;
                }
                finally
                {
                    client.Close();
                }
            }
        }
    }
}
