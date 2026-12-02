using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace TwinPlay
{
    internal sealed class GuestSession
    {
        private static readonly byte[] Leave = Wire.Encode(Message.Leave);
        private readonly object connectionGate = new object();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly IPEndPoint destination;
        private readonly IPAddress source;
        private readonly string invitation;
        private readonly string roomCode;
        private readonly Guid credential;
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
        private readonly Action<GuestSession> reconnecting;
        private readonly Queue<ClockSample> clockSamples = new Queue<ClockSample>();
        private Connection current;
        private RelayRoomInfo resolvedRoom;
        private PlaybackState hostPlayback;
        private double clockSent;
        private double? localMinusHost;

        public GuestSession(IPAddress source, IPAddress host, Guid id, string name,
            Action<GuestSession, EpisodePlaylist, Member[], PlaybackState> admitted,
            Action<GuestSession, Member[]> changed, Action<GuestSession, PlaybackState> playbackChanged,
            Action<GuestSession, MemberLatency[]> latenciesChanged,
            Action<GuestSession, string> finished, Action<GuestSession, ComparisonFrame> frameReceived,
            Action<GuestSession, AlignmentSource> alignmentSourceChanged,
            Action<GuestSession, Guid, AlignmentStatus> alignmentStatusChanged,
            Action<GuestSession, Guid, EpisodePlaylist> playlistReceived,
            string invitation = null, Action<GuestSession> reconnecting = null, string roomCode = null)
        {
            this.source = source;
            this.invitation = invitation;
            this.roomCode = roomCode;
            this.reconnecting = reconnecting;
            if (!SupportsResume)
                destination = new IPEndPoint(host, Network.Port);
            else
            {
                var bytes = new byte[16];
                using (var random = RandomNumberGenerator.Create())
                    random.GetBytes(bytes);
                credential = new Guid(bytes);
            }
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
        }

        public bool UsesRelay { get { return invitation != null; } }
        private bool HasPaths { get { return roomCode != null; } }
        private bool SupportsResume { get { return UsesRelay || HasPaths; } }
        private Message RosterMessage { get { return HasPaths ? Message.RoomRoster : UsesRelay ? Message.RelayRoster : Message.Roster; } }
        public Guid Id { get { return id; } }

        public static string NormalizeRoomCode(string text)
        {
            var digits = text.Where(character => !char.IsWhiteSpace(character)).ToArray();
            if (digits.Length != 8 || digits.Any(character => character < '0' || character > '9'))
                throw new ArgumentException("请输入 8 位数字房间号。");
            return new string(digits);
        }

        public void Start()
        {
            Network.StartWorker(Run);
        }

        private void Run()
        {
            var result = HasPaths ? "房间暂时不可用，请核对房间号和房主状态，稍后重试。" :
                UsesRelay ? "无法加入云中转房间。请确认邀请有效，房主仍在房间。" :
                "连接失败。请确认房主已开房，两台电脑已加入同一个 Radmin 私网。";
            bool admittedOnce = false;
            double? retryUntil = null;
            int retryDelay = 500;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    Connection connection = null;
                    try
                    {
                        connection = OpenConnection();
                        lock (connectionGate)
                        {
                            if (stop.IsCancellationRequested)
                                return;
                            current = connection;
                        }
                        Network.SetStreamTimeouts(connection.Stream, Network.HandshakeTimeout);
                        clockSamples.Clear();
                        localMinusHost = null;
                        clockSent = 0;
                        if (!connection.StartAdmission(SupportsResume ? Wire.RelayHello(id, name, credential, admittedOnce, HasPaths) : Wire.Hello(id, name)))
                            return;
                        EpisodePlaylist playlist;
                        Member[] members;
                        var rejection = ReadAdmission(connection, admittedOnce, out playlist, out members);
                        if (rejection != null)
                        {
                            result = rejection;
                            return;
                        }
                        Network.SetStreamTimeouts(connection.Stream, Network.ReadTimeout);
                        lock (connectionGate)
                        {
                            if (stop.IsCancellationRequested)
                                return;
                            connection.Admitted = true;
                        }
                        Network.StartWorker(connection.WriteRequests);
                        if (admittedOnce)
                            RoomLog.Write(HasPaths ? "GUEST_MEMBER_RESUMED path=" + connection.Path : "GUEST_RELAY_RESUMED");
                        admittedOnce = true;
                        retryUntil = null;
                        retryDelay = 500;
                        RoomLog.Write("GUEST_ROSTER members=" + members.Length);
                        RoomLog.Write("GUEST_PLAYBACK " + hostPlayback);
                        admitted(this, playlist, members, hostPlayback.AtLocalAnchor(PlaybackState.Now));
                        Receive(connection);
                        result = "房主已结束房间。";
                        return;
                    }
                    catch (Exception error)
                    {
                        if (stop.IsCancellationRequested)
                            return;
                        if (!Network.IsConnectionError(error))
                            throw;
                        RoomLog.Write("GUEST_CONNECTION_STOP " + error.GetType().Name + (SupportsResume ? "" : ": " + error.Message));
                        if (!SupportsResume)
                        {
                            if (admittedOnce)
                                result = "与房主的连接已中断。可在房主仍开房时重新加入。";
                            return;
                        }
                        var failure = error as RelayTransportException;
                        if (failure != null && (!failure.Retryable || (!retryUntil.HasValue && !admittedOnce)))
                        {
                            if (HasPaths && failure.Failure == RelayFailure.Network)
                                result = "房间服务暂时不可用，请稍后重试。";
                            else
                                result = failure.Failure == RelayFailure.Ended ? "房主已结束房间。" : failure.Message;
                            return;
                        }
                        if (error is InvalidDataException || error is FormatException)
                        {
                            if (admittedOnce)
                                result = "房间数据无法读取。请重新加入房间。";
                            return;
                        }
                        if (!admittedOnce && connection == null && !retryUntil.HasValue)
                            return;
                    }
                    finally
                    {
                        lock (connectionGate)
                            if (current == connection)
                                current = null;
                        if (connection != null && !connection.Leaving)
                            connection.Close();
                    }

                    if (!retryUntil.HasValue)
                    {
                        retryUntil = PlaybackState.Now + (admittedOnce ? Network.RelayRetrySeconds : Network.HandshakeTimeout / 1000.0);
                        if (admittedOnce)
                        {
                            result = HasPaths ? "房间重连超时。可在房主仍开房时重新加入。" : "云中转重连超时。可在房主仍开房时重新加入。";
                            RoomLog.Write(HasPaths ? "GUEST_MEMBER_RECONNECTING" : "GUEST_RELAY_RECONNECTING");
                            if (reconnecting != null && !stop.IsCancellationRequested)
                                reconnecting(this);
                        }
                    }
                    var remaining = (retryUntil.Value - PlaybackState.Now) * 1000;
                    if (remaining <= retryDelay || stop.Token.WaitHandle.WaitOne(retryDelay))
                        return;
                    retryDelay = Math.Min(4000, retryDelay * 2);
                }
            }
            finally
            {
                if (!stop.IsCancellationRequested)
                    finished(this, result);
            }
        }

        private Connection OpenConnection()
        {
            if (HasPaths)
                return OpenRoomCode();
            if (UsesRelay)
            {
                var connection = new Connection(RelayTransport.Connect(invitation));
                RoomLog.Write("GUEST_RELAY_CONNECTED");
                return connection;
            }

            var client = new TcpClient(AddressFamily.InterNetwork);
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
                return new Connection(client.GetStream(), client);
            }
            catch
            {
                client.Close();
                throw;
            }
        }

        private Connection OpenRoomCode()
        {
            stop.Token.ThrowIfCancellationRequested();
            try
            {
                var lookup = RelayTransport.ResolveRoomCode(roomCode);
                if (resolvedRoom != null && !string.Equals(resolvedRoom.Invitation, lookup.Invitation, StringComparison.Ordinal))
                    throw new RelayTransportException(RelayFailure.Ended, "房主已结束房间。");
                resolvedRoom = lookup;
            }
            catch (RelayTransportException error)
            {
                if (resolvedRoom == null || error.Failure != RelayFailure.Network && error.Failure != RelayFailure.Unavailable)
                    throw;
                // A directory outage does not invalidate an authenticated room identity.
            }

            stop.Token.ThrowIfCancellationRequested();
            RoomPath path;
            var direct = DirectRoomGuest.Open(resolvedRoom.DirectDescriptor, stop.Token, out path);
            if (direct != null)
            {
                RoomLog.Write("GUEST_MEMBER_CONNECTED path=" + path);
                return new Connection(direct, path: path);
            }
            stop.Token.ThrowIfCancellationRequested();
            var relay = RelayTransport.Connect(resolvedRoom.Invitation);
            RoomLog.Write("GUEST_MEMBER_CONNECTED path=Relay");
            return new Connection(relay, path: RoomPath.Relay);
        }

        private void Receive(Connection connection)
        {
            var comparisons = new ComparisonReader();
            while (!stop.IsCancellationRequested)
            {
                using (var input = Wire.Read(connection.Stream))
                {
                    var message = (Message)input.ReadByte();
                    if (message == RosterMessage)
                    {
                        var members = ReadRoster(input, connection);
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
                        connection.Send(Wire.Encode(Message.Pong, output => output.Write(sent)));
                        SendClockRequest(connection);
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
                    RoomLog.Write("GUEST_ROOM_ENDED");
                    return;
                }
            }
        }

        private string ReadAdmission(Connection connection, bool resume, out EpisodePlaylist playlist, out Member[] members)
        {
            playlist = null;
            members = null;
            using (var input = Wire.Read(connection.Stream))
            {
                var message = (Message)input.ReadByte();
                if (message != (resume ? Message.RelayResumed : Message.JoinedPlaylist))
                {
                    Wire.RequireEnd(input);
                    switch (message)
                    {
                        case Message.Ended: return "房主已结束房间。";
                        case Message.Full: return "房间已满。";
                        case Message.ResumeRejected: return HasPaths ? "这次连接已失效。请重新输入房间号加入。" : "这次加入已失效。请重新取得邀请后加入。";
                        case Message.Incompatible: return "两端的 TwinPlay 版本不匹配。请使用相同版本。";
                        default: throw new InvalidDataException("Admission required.");
                    }
                }
                if (!resume)
                    playlist = EpisodePlaylist.ReadPublic(input);
                Wire.RequireEnd(input);
            }
            using (var input = Wire.Read(connection.Stream))
            {
                if ((Message)input.ReadByte() != RosterMessage)
                    throw new InvalidDataException("Initial roster required.");
                members = ReadRoster(input, connection);
            }
            using (var input = Wire.Read(connection.Stream))
            {
                if ((Message)input.ReadByte() != Message.PlaybackState)
                    throw new InvalidDataException("Initial playback state required.");
                hostPlayback = Wire.ReadPlayback(input);
            }
            return null;
        }

        private Member[] ReadRoster(BinaryReader input, Connection connection)
        {
            var members = Wire.ReadRoster(input, id, UsesRelay, HasPaths);
            if (HasPaths && members.First(member => member.Id == id).Path != connection.Path)
                throw new InvalidDataException("Unexpected member path.");
            return members;
        }

        private void SendClockRequest(Connection connection)
        {
            clockSent = PlaybackState.Now;
            connection.Send(Wire.Encode(Message.ClockRequest, output => output.Write(clockSent)));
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
            Connection connection;
            lock (connectionGate)
                connection = !stop.IsCancellationRequested && current != null && current.Admitted ? current : null;
            if (connection != null && !connection.Requests.QueueControl(packet))
            {
                RoomLog.Write("GUEST_REQUEST_QUEUE_FULL");
                connection.Close();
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

        public void Exit()
        {
            Connection connection;
            lock (connectionGate)
            {
                connection = current;
                if (connection != null)
                    connection.BeginLeave();
                stop.Cancel();
            }
            if (connection != null)
                connection.LeaveRoom();
        }

        private sealed class Connection
        {
            private readonly object sendGate = new object();
            private readonly TcpClient client;
            private int closed;
            private int leaving;
            private bool admissionSent;
            public readonly Stream Stream;
            public readonly RoomPath Path;
            public readonly RoomOutbox Requests = new RoomOutbox();
            public bool Admitted;
            public bool Leaving { get { return Volatile.Read(ref leaving) != 0; } }

            public Connection(Stream stream, TcpClient client = null, RoomPath path = RoomPath.Unknown)
            {
                Stream = stream;
                this.client = client;
                Path = path;
            }

            public bool StartAdmission(byte[] packet)
            {
                lock (sendGate)
                {
                    if (Volatile.Read(ref closed) != 0 || Leaving)
                        return false;
                    // A concurrent leave follows Hello on this stream, even if the reply is still pending.
                    admissionSent = true;
                    Stream.Write(packet, 0, packet.Length);
                    return true;
                }
            }

            public void Send(byte[] packet)
            {
                lock (sendGate)
                {
                    if (Volatile.Read(ref closed) != 0 || Leaving)
                        return;
                    Stream.Write(packet, 0, packet.Length);
                }
            }

            public void WriteRequests()
            {
                try
                {
                    for (var packet = Requests.Take(); packet != null; packet = Requests.Take())
                    {
                        if (Volatile.Read(ref closed) != 0 || Leaving)
                            return;
                        Send(packet);
                    }
                }
                catch (Exception error)
                {
                    if (!Network.IsConnectionError(error))
                        throw;
                    Close();
                }
            }

            public void BeginLeave()
            {
                Interlocked.Exchange(ref leaving, 1);
                Requests.Complete();
            }

            public void LeaveRoom()
            {
                lock (sendGate)
                {
                    try
                    {
                        if (Volatile.Read(ref closed) != 0 || !admissionSent)
                            return;
                        Stream.Write(Leave, 0, Leave.Length);
                        if (client != null)
                            client.Client.Shutdown(SocketShutdown.Send);
                        RoomLog.Write("GUEST_SENT_LEAVE");
                    }
                    catch (Exception error)
                    {
                        if (!Network.IsConnectionError(error))
                            throw;
                    }
                    finally { Close(); }
                }
            }

            public void Close()
            {
                if (Interlocked.Exchange(ref closed, 1) != 0)
                    return;
                Requests.Complete();
                if (client == null)
                    Stream.Dispose();
                else
                    client.Close();
            }
        }
    }
}
