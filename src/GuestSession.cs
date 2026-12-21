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
        private readonly Action<GuestSession, bool> chatAvailable;
        private readonly Action<GuestSession, RoomChatEntry[]> chatReceived;
        private readonly Action<GuestSession, Guid, CinemaResult> cinemaResult;
        private readonly Action<GuestSession, Guid, CinemaResult, long> cinemaEditReceived;
        private readonly Action<GuestSession, Guid, ShortResult> shortResult;
        private readonly Action<GuestSession, ShortReservations> shortReservationsChanged;
        private readonly Action<GuestSession, PlaybackHealthSnapshot> memberPlaybackChanged;
        private readonly Queue<ClockSample> clockSamples = new Queue<ClockSample>();
        private readonly RelayRouteReports routeReports;
        private Connection current;
        private RelayRoomInfo resolvedRoom;
        private PlaybackState hostPlayback;
        private double clockSent;
        private double? localMinusHost;
        private int lastChatSequence;
        private int upgradeRoundsStarted;
        private int upgradeRoundsFailed;
        private double nextUpgradeAt;
        private bool directEstablished;

        public GuestSession(IPAddress source, IPAddress host, Guid id, string name,
            Action<GuestSession, EpisodePlaylist, Member[], PlaybackState> admitted,
            Action<GuestSession, Member[]> changed, Action<GuestSession, PlaybackState> playbackChanged,
            Action<GuestSession, MemberLatency[]> latenciesChanged,
            Action<GuestSession, string> finished, Action<GuestSession, ComparisonFrame> frameReceived,
            Action<GuestSession, AlignmentSource> alignmentSourceChanged,
            Action<GuestSession, Guid, AlignmentStatus> alignmentStatusChanged,
            Action<GuestSession, Guid, EpisodePlaylist> playlistReceived,
            string invitation = null, Action<GuestSession> reconnecting = null, string roomCode = null,
            Action<GuestSession, bool> chatAvailable = null, Action<GuestSession, RoomChatEntry[]> chatReceived = null,
            Action<GuestSession, Guid, CinemaResult> cinemaResult = null,
            Action<GuestSession, Guid, ShortResult> shortResult = null,
            Action<GuestSession, Guid, CinemaResult, long> cinemaEditReceived = null,
            Action<GuestSession, ShortReservations> shortReservationsChanged = null,
            Action<GuestSession, PlaybackHealthSnapshot> memberPlaybackChanged = null)
        {
            this.source = source;
            this.invitation = invitation;
            this.roomCode = roomCode;
            this.reconnecting = reconnecting;
            this.chatAvailable = chatAvailable;
            this.chatReceived = chatReceived;
            this.cinemaResult = cinemaResult;
            this.cinemaEditReceived = cinemaEditReceived;
            this.shortResult = shortResult;
            this.shortReservationsChanged = shortReservationsChanged;
            this.memberPlaybackChanged = memberPlaybackChanged;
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
            routeReports = new RelayRouteReports(id, stop.Token);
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
                        var hello = SupportsResume
                            ? Wire.RelayHello(id, name, credential, admittedOnce, HasPaths)
                            : Wire.Hello(id, name);
                        if (!connection.StartAdmission(hello))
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
                        if (chatAvailable != null)
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(RoomChatEntry.CapabilityProbe)));
                        if (shortReservationsChanged != null)
                        {
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(Wire.ShortReservationProbe)));
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(Wire.ShortRecentProbe)));
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(Wire.ShortHistoryPositionProbe)));
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(Wire.ShortLookaheadProbe)));
                        }
                        if (HasPaths)
                        {
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(Wire.UpgradeProbe)));
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(Wire.RouteStatusProbe)));
                        }
                        if (memberPlaybackChanged != null)
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(Wire.MemberPlaybackProbe)));
                        if (shortResult != null)
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(Wire.ShortHistoryProbe)));
                        if (cinemaEditReceived != null || cinemaResult != null)
                            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(Wire.CinemaUndoProbe)));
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
                bool notify = !stop.IsCancellationRequested;
                stop.Cancel();
                if (notify)
                    finished(this, result);
            }
        }

        private Connection OpenConnection()
        {
            if (HasPaths)
                return OpenRoomCode();
            if (UsesRelay)
            {
                var connection = new Connection(RelayTransport.Connect(invitation, stop.Token));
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
                var lookup = RelayTransport.ResolveRoomCode(roomCode, stop: stop.Token);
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
            var relay = RelayTransport.Connect(resolvedRoom.Invitation, stop.Token);
            RoomLog.Write("GUEST_MEMBER_CONNECTED path=Relay");
            return new Connection(relay, path: RoomPath.Relay);
        }

        private void UpgradeInBackground(Connection connection, RelayRoomInfo relayRoom)
        {
            using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, connection.Closed))
            {
                var token = lifetime.Token;
                RelayRoomInfo wanRoom = null;
                try
                {
                    if (token.WaitHandle.WaitOne(1000))
                        return;
                    while (true)
                    {
                        int round = 0;
                        int delay;
                        lock (connectionGate)
                        {
                            if (current != connection || directEstablished || upgradeRoundsStarted == UpgradeRoundLimit ||
                                token.IsCancellationRequested)
                                return;
                            delay = (int)Math.Ceiling((nextUpgradeAt - PlaybackState.Now) * 1000);
                            if (delay <= 0)
                                round = ++upgradeRoundsStarted;
                        }
                        if (delay > 0)
                        {
                            if (token.WaitHandle.WaitOne(delay))
                                return;
                            continue;
                        }

                        RoomLog.Write("GUEST_UPGRADE_ROUND round=" + round);
                        try
                        {
                            if (DirectRoomGuest.TryUpgrade(relayRoom.DirectDescriptor, token,
                                (stream, path, timeout) => TryUpgrade(connection, stream, path, token, timeout)))
                                return;
                            if (WebViewRuntime.Current.State.CanUseWebView)
                            {
                                if (wanRoom == null)
                                    wanRoom = ResolveWan(relayRoom, token);
                                var candidate = wanRoom != null && wanRoom.SupportsWan
                                    ? WanRoomGuest.Open(wanRoom.Invitation, token) : null;
                                if (candidate != null)
                                {
                                    if (TryUpgrade(connection, candidate, RoomPath.Wan, token, UpgradeTimeout))
                                        return;
                                    candidate.Dispose();
                                }
                                else if (wanRoom == null || !wanRoom.SupportsWan)
                                    RoomLog.Write("GUEST_UPGRADE_WAN_UNAVAILABLE");
                            }
                            else
                                RoomLog.Write("GUEST_UPGRADE_WAN_SKIPPED_WEBVIEW");
                            lock (connectionGate)
                            {
                                // A disconnected round still spent a start, but never finished on ECS.
                                if (current != connection || connection.Path != RoomPath.Relay || token.IsCancellationRequested)
                                    return;
                                upgradeRoundsFailed++;
                                RoomLog.Write("GUEST_UPGRADE_ROUND_FAILED round=" + round);
                                StageRelayOutcome(connection);
                            }
                        }
                        finally
                        {
                            lock (connectionGate)
                                nextUpgradeAt = PlaybackState.Now + 4;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (!token.IsCancellationRequested)
                        throw;
                }
            }
        }

        private RelayRoomInfo ResolveWan(RelayRoomInfo original, CancellationToken token)
        {
            try
            {
                var info = RelayTransport.ResolveRoomCode(roomCode, useWan: true, stop: token);
                return string.Equals(info.Invitation, original.Invitation, StringComparison.Ordinal) ? info : null;
            }
            catch (RelayTransportException error)
            {
                RoomLog.Write("GUEST_UPGRADE_WAN_LOOKUP_FAILED " + error.Failure);
                return null;
            }
        }

        private const int UpgradeRoundLimit = 2;
        private const int UpgradeTimeout = 2500;

        private bool TryUpgrade(Connection connection, Stream stream, RoomPath path, CancellationToken token, int timeout)
        {
            Guid challenge;
            try
            {
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
                using (limit.Token.Register(stream.Dispose))
                {
                    limit.CancelAfter(timeout);
                    var hello = Wire.UpgradeHello(id, credential);
                    stream.Write(hello, 0, hello.Length);
                    using (var input = Wire.Read(stream))
                    {
                        if ((Message)input.ReadByte() != Message.UpgradeReady)
                            throw new InvalidDataException("Upgrade capability required.");
                        challenge = Wire.ReadId(input);
                        if (challenge == Guid.Empty || (RoomPath)input.ReadByte() != path)
                            throw new InvalidDataException("Invalid upgrade candidate.");
                        Wire.RequireEnd(input);
                    }
                    using (var input = Wire.Read(stream))
                    {
                        if ((Message)input.ReadByte() != Message.RoomRoster ||
                            Wire.ReadRoster(input, id, withPath: true).First(member => member.Id == id).Path != path)
                            throw new InvalidDataException("Invalid upgrade roster.");
                    }
                    using (var input = Wire.Read(stream))
                    {
                        if ((Message)input.ReadByte() != Message.PlaybackState)
                            throw new InvalidDataException("Invalid upgrade playback.");
                        Wire.ReadPlayback(input);
                    }
                    Network.SetStreamTimeouts(stream, Network.ReadTimeout);
                    limit.Token.ThrowIfCancellationRequested();
                }
                return connection.CommitUpgrade(stream, path, challenge);
            }
            catch (Exception error)
            {
                if (!DirectRoomHost.IsDirectError(error) && !(error is OperationCanceledException))
                    throw;
                RoomLog.Write("GUEST_UPGRADE_CANDIDATE_FAILED path=" + path + " " + error.GetType().Name);
                return false;
            }
        }

        private void Receive(Connection connection)
        {
            var comparisons = new ComparisonReader();
            while (!stop.IsCancellationRequested || connection.UpgradeInProgress)
            {
                using (var input = Wire.Read(connection.Stream))
                {
                    var message = (Message)input.ReadByte();
                    if (message == Message.UpgradeBarrier || message == Message.UpgradeRejected)
                    {
                        var challenge = Wire.ReadId(input);
                        Wire.RequireEnd(input);
                        if (message == Message.UpgradeBarrier)
                            connection.VerifyUpgrade(challenge);
                        else
                            connection.RejectUpgrade(challenge);
                        continue;
                    }
                    if (message == RosterMessage || message == Message.RoomRouteRoster && connection.RouteStatusSupported)
                    {
                        var members = ReadRoster(input, connection, message == Message.RoomRouteRoster);
                        RoomLog.Write("GUEST_ROSTER members=" + members.Length);
                        changed(this, members);
                        continue;
                    }
                    if (message == Message.PlaybackState || message == Message.CinemaUndoPlayback && connection.CinemaUndoSupported)
                    {
                        var next = Wire.ReadPlayback(input, includesCinemaUndo: message == Message.CinemaUndoPlayback);
                        if (next.Revision < hostPlayback.Revision ||
                            (next.Revision == hostPlayback.Revision && next.Anchor <= hostPlayback.Anchor))
                            continue;
                        bool refreshed = next.Revision == hostPlayback.Revision;
                        hostPlayback = next.WithViewing(next.Viewing ?? hostPlayback.Viewing);
                        RoomLog.Write((refreshed ? "GUEST_SYNC " : "GUEST_PLAYBACK ") + hostPlayback);
                        PublishPlayback(PlaybackState.Now);
                        continue;
                    }
                    if (message == Message.MemberPlaybackSnapshot && connection.MemberPlaybackSupported)
                    {
                        var snapshot = PlaybackHealthSnapshot.Read(input, PlaybackState.Now);
                        if (snapshot.Key.Matches(hostPlayback))
                            memberPlaybackChanged(this, snapshot);
                        continue;
                    }
                    if (message == Message.ClockReply)
                    {
                        ReadClockReply(connection, input);
                        continue;
                    }
                    if (message == Message.CinemaEdited)
                    {
                        var token = Wire.ReadId(input);
                        var result = (CinemaResult)input.ReadByte();
                        long assignedEntryId = Wire.ReadSequence(input);
                        Wire.RequireEnd(input);
                        if (token == Guid.Empty || result < CinemaResult.Applied || result > CinemaResult.Unavailable ||
                            assignedEntryId != 0 && result != CinemaResult.Applied)
                            throw new InvalidDataException("Invalid cinema result.");
                        if (cinemaEditReceived != null)
                            cinemaEditReceived(this, token, result, assignedEntryId);
                        else if (cinemaResult != null)
                            cinemaResult(this, token, result);
                        continue;
                    }
                    if (message == Message.ShortReservations && connection.ShortReservationsSupported)
                    {
                        var reservations = ShortReservations.Read(input, connection.ShortRecentSupported,
                            connection.ShortHistoryPositionSupported, connection.ShortLookaheadSupported);
                        shortReservationsChanged(this, reservations);
                        continue;
                    }
                    if (message == Message.ShortResult)
                    {
                        var token = Wire.ReadId(input);
                        var result = (ShortResult)input.ReadByte();
                        Wire.RequireEnd(input);
                        if (token == Guid.Empty || result < ShortResult.Applied || result > ShortResult.Unavailable)
                            throw new InvalidDataException("Invalid short-video result.");
                        if (shortResult != null)
                            shortResult(this, token, result);
                        continue;
                    }
                    if (message == Message.ChatReady)
                    {
                        int cursor = input.ReadInt32();
                        int replayThrough = input.ReadInt32();
                        Wire.RequireEnd(input);
                        if (!connection.ChatOpening || connection.ChatSubscribed || cursor < 0 || replayThrough < cursor ||
                            (lastChatSequence != 0 && cursor != lastChatSequence))
                            throw new InvalidDataException("Invalid chat cursor.");
                        connection.ChatSubscribed = true;
                        connection.ChatCursor = cursor;
                        connection.ChatReplayThrough = replayThrough;
                        if (cursor == replayThrough)
                            FinishChatReplay(connection);
                        continue;
                    }
                    if (message == Message.ChatEntry)
                    {
                        if (!connection.ChatSubscribed)
                            throw new InvalidDataException("Chat subscription required.");
                        RoomChatEntry entry;
                        try { entry = RoomChatEntry.Read(input); }
                        catch (ArgumentException) { throw new InvalidDataException("Invalid chat entry."); }
                        if (entry.Sequence != connection.ChatCursor + 1)
                            throw new InvalidDataException("Invalid chat sequence.");
                        connection.ChatCursor = entry.Sequence;
                        if (connection.ChatReady)
                        {
                            lastChatSequence = entry.Sequence;
                            if (chatReceived != null)
                                chatReceived(this, new[] { entry });
                        }
                        else
                        {
                            connection.ChatReplay.Add(entry);
                            if (entry.Sequence == connection.ChatReplayThrough)
                                FinishChatReplay(connection);
                        }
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
                        connection.Queue(Wire.Encode(Message.Pong, output => output.Write(sent)));
                        if (HasPaths && connection.Path == RoomPath.Relay)
                        {
                            lock (connectionGate)
                            {
                                if (!connection.RelayAdmissionTick.HasValue)
                                    connection.RelayAdmissionTick = sent;
                                StageRelayOutcome(connection);
                            }
                        }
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

        private Member[] ReadRoster(BinaryReader input, Connection connection, bool withRouteStatus = false)
        {
            var members = Wire.ReadRoster(input, id, UsesRelay, HasPaths, withRouteStatus);
            if (HasPaths)
            {
                int index = Array.FindIndex(members, member => member.Id == id);
                var reported = members[index].Path;
                if (reported == connection.Path)
                    connection.AwaitingRouteRoster = false;
                else if (connection.AwaitingRouteRoster && reported == RoomPath.Relay)
                    // Keep ordered roster changes queued during verification, with our actual path.
                    members[index] = members[index].WithPath(connection.Path);
                else
                    throw new InvalidDataException("Unexpected member path.");
            }
            return members;
        }

        // The initial Ping carries the same host tick the relay observes when the guest returns Pong.
        // The room status travels on this member's ordered stream, independently of the cloud ACK.
        private void StageRelayOutcome(Connection connection)
        {
            if (upgradeRoundsFailed != UpgradeRoundLimit || directEstablished ||
                current != connection || connection.Path != RoomPath.Relay ||
                !connection.RelayAdmissionTick.HasValue || stop.IsCancellationRequested)
                return;
            var tick = connection.RelayAdmissionTick.Value;
            if (!connection.RelayOutcomeStaged)
            {
                connection.RelayOutcomeStaged = true;
                routeReports.Stage(resolvedRoom.Invitation, RelayRouteReports.AttemptsExhausted, tick);
            }
            if (connection.RouteStatusSupported && !connection.RelayOutcomeSent)
            {
                connection.RelayOutcomeSent = true;
                connection.Queue(Wire.Encode(Message.RelayAttemptsExhausted, output => output.Write(tick)));
            }
        }

        private void SendClockRequest(Connection connection)
        {
            clockSent = PlaybackState.Now;
            if (connection.UpgradeTick.HasValue)
                connection.UpgradeClockSent = clockSent;
            connection.Queue(Wire.Encode(Message.ClockRequest, output => output.Write(clockSent)));
        }

        private void FinishChatReplay(Connection connection)
        {
            lastChatSequence = connection.ChatCursor;
            if (chatReceived != null && connection.ChatReplay.Count > 0)
                chatReceived(this, connection.ChatReplay.ToArray());
            connection.ChatReplay.Clear();
            lock (connectionGate)
                connection.ChatReady = true;
            chatAvailable(this, true);
        }

        private void ReadClockReply(Connection connection, BinaryReader input)
        {
            double received = PlaybackState.Now;
            double sent = Wire.ReadClock(input);
            double hostTime = Wire.ReadClock(input);
            Wire.RequireEnd(input);
            if (sent == Wire.CinemaUndoProbe)
            {
                connection.CinemaUndoSupported = hostTime == Wire.CinemaUndoCapability;
                return;
            }
            if (sent == Wire.MemberPlaybackProbe)
            {
                connection.MemberPlaybackSupported = memberPlaybackChanged != null && hostTime == Wire.MemberPlaybackCapability;
                return;
            }
            if (sent == Wire.ShortHistoryProbe)
            {
                lock (connectionGate)
                    connection.ShortHistorySupported = shortResult != null && hostTime == Wire.ShortHistoryCapability;
                return;
            }
            if (sent == Wire.ShortLookaheadProbe)
            {
                lock (connectionGate)
                    connection.ShortLookaheadSupported = connection.ShortHistoryPositionSupported &&
                        hostTime == Wire.ShortLookaheadCapability;
                return;
            }
            if (sent == Wire.ShortHistoryPositionProbe)
            {
                connection.ShortHistoryPositionSupported = connection.ShortRecentSupported &&
                    hostTime == Wire.ShortHistoryPositionCapability;
                return;
            }
            if (sent == Wire.ShortRecentProbe)
            {
                lock (connectionGate)
                    connection.ShortRecentSupported = connection.ShortReservationsSupported && hostTime == Wire.ShortRecentCapability;
                return;
            }
            if (sent == Wire.ShortReservationProbe)
            {
                lock (connectionGate)
                    connection.ShortReservationsSupported = shortReservationsChanged != null && hostTime == Wire.ShortReservationCapability;
                return;
            }
            if (sent == Wire.UpgradeProbe)
            {
                if (hostTime == Wire.UpgradeCapability && !connection.UpgradeProbed)
                {
                    connection.UpgradeProbed = true;
                    var room = resolvedRoom;
                    Network.StartWorker(() => UpgradeInBackground(connection, room));
                }
                return;
            }
            if (sent == Wire.RouteStatusProbe)
            {
                lock (connectionGate)
                {
                    connection.RouteStatusSupported = hostTime == Wire.RouteStatusCapability;
                    StageRelayOutcome(connection);
                }
                return;
            }
            if (sent == RoomChatEntry.CapabilityProbe && chatAvailable != null && !connection.ChatOpening)
            {
                if (hostTime == RoomChatEntry.CapabilityReply)
                {
                    connection.ChatOpening = true;
                    connection.Queue(Wire.Encode(Message.ChatOpen, output => output.Write(lastChatSequence)));
                }
                else
                    chatAvailable(this, false);
                return;
            }
            if (sent != clockSent)
                return;
            if (connection.UpgradeTick.HasValue && connection.UpgradeClockSent == sent)
            {
                lock (connectionGate)
                    directEstablished = true;
                RoomLog.Write("GUEST_UPGRADE_STABLE path=" + connection.Path);
                routeReports.Stage(resolvedRoom.Invitation, (byte)connection.Path, connection.UpgradeTick.Value);
                connection.UpgradeTick = null;
            }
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

        public bool SupportsCinemaUndo
        {
            get { lock (connectionGate) return current != null && current.CinemaUndoSupported; }
        }

        public bool EditCinema(Guid token, CinemaCommand command)
        {
            if (token == Guid.Empty)
                throw new ArgumentException("Invalid cinema request token.", "token");
            if (command.Action == CinemaAction.UndoLayout && !SupportsCinemaUndo)
                return false;
            return QueueRequest(Wire.Encode(Message.CinemaEdit, output =>
            {
                output.Write(token.ToByteArray());
                command.Write(output);
            }));
        }

        public bool SupportsShortLookahead
        {
            get { lock (connectionGate) return current != null && current.ShortLookaheadSupported; }
        }

        public bool SupportsShortRecent
        {
            get { lock (connectionGate) return current != null && current.ShortRecentSupported; }
        }

        public bool SupportsShortHistory
        {
            get { lock (connectionGate) return current != null && current.ShortHistorySupported; }
        }

        public bool MoveShortHistory(Guid token, long selection, bool forward, long revision)
        {
            lock (connectionGate)
                return current != null && current.ShortHistorySupported &&
                    QueueRequest(Wire.Encode(Message.ShortNavigate, output =>
                    {
                        output.Write(token.ToByteArray());
                        output.Write(selection);
                        output.Write(forward);
                        output.Write(revision);
                    }));
        }

        public bool PublishShortWork(Guid token, long selection, ShortWork work, Guid automaticRequestId = default(Guid),
            long? revision = null)
        {
            if (work == null)
                throw new ArgumentNullException("work");
            return QueueShortRequest(Message.ShortPublish, token, selection, automaticRequestId, work, Guid.Empty, revision);
        }

        public bool FailShortAdvance(Guid token, long selection, Guid requestId, long? revision = null)
        {
            return QueueShortRequest(Message.ShortFailed, token, selection, requestId, null, Guid.Empty, revision);
        }

        public bool ReserveShortWork(long selection, Guid token, ShortWork work, ShortWork[] additional = null)
        {
            lock (connectionGate)
                return current != null && current.ShortReservationsSupported && QueueRequest(Wire.Encode(Message.ShortReserve, output =>
                {
                    output.Write(selection);
                    output.Write(token.ToByteArray());
                    output.Write(work != null);
                    if (work != null)
                        work.Write(output);
                    if (current.ShortLookaheadSupported)
                        ShortReservations.WriteWorks(output, additional ?? new ShortWork[0]);
                }));
        }

        public bool UseShortReservation(Guid token, long selection, Guid reservation, Guid request, long? revision = null)
        {
            return QueueShortRequest(Message.ShortUseReservation, token, selection, request, null, reservation, revision);
        }

        private bool QueueShortRequest(Message message, Guid token, long selection, Guid request, ShortWork work,
            Guid reservation, long? revision)
        {
            if (token == Guid.Empty || message == Message.ShortUseReservation && reservation == Guid.Empty)
                throw new ArgumentException("Invalid short-video request token.");
            lock (connectionGate)
            {
                var connection = current;
                if (connection == null || message == Message.ShortUseReservation && !connection.ShortReservationsSupported)
                    return false;
                return QueueRequest(Wire.Encode(message, output =>
                {
                    output.Write(token.ToByteArray());
                    output.Write(selection);
                    output.Write(request.ToByteArray());
                    if (work != null)
                        work.Write(output);
                    if (reservation != Guid.Empty)
                        output.Write(reservation.ToByteArray());
                    if (connection.ShortHistorySupported && revision.HasValue)
                        output.Write(revision.Value);
                }));
            }
        }

        public void ReportShortEnd(long selection, long episodeRun, long timeline)
        {
            QueueRequest(Wire.Encode(Message.ShortEnded, output =>
            {
                output.Write(selection);
                output.Write(episodeRun);
                output.Write(timeline);
            }));
        }

        public bool SendChat(Guid token, string text)
        {
            var normalized = RoomChatEntry.Normalize(text);
            lock (connectionGate)
                return !stop.IsCancellationRequested && current != null && current.ChatReady &&
                    current.Requests.QueueChatRequest(Wire.Encode(Message.ChatSubmit, output =>
                    {
                        output.Write(token.ToByteArray());
                        output.Write(normalized);
                    }));
        }

        public void UpdatePlaylist(EpisodePlaylist episodes)
        {
            QueueRequest(Wire.Playlist(episodes));
        }

        public void RequestPlaylist(Guid request, Guid donor)
        {
            QueueRequest(Wire.PlaylistRequest(request, donor));
        }

        public bool ReportLocalPlayback(PlaybackHealthKey key, PlaybackHealth health)
        {
            var connection = Volatile.Read(ref current);
            if (connection == null || !connection.MemberPlaybackSupported || connection.Leaving ||
                connection.Closed.IsCancellationRequested)
                return false;
            return connection.Requests.QueuePlaybackHealth(Wire.Encode(Message.MemberPlaybackReport, output =>
            {
                key.Write(output);
                output.Write((byte)health);
            }));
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

        private bool QueueRequest(byte[] packet)
        {
            Connection connection;
            lock (connectionGate)
                connection = !stop.IsCancellationRequested && current != null && current.Admitted ? current : null;
            return connection != null && connection.Queue(packet);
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
            private readonly CancellationTokenSource closedLifetime = new CancellationTokenSource();
            private readonly ManualResetEventSlim routeReady = new ManualResetEventSlim(true);
            private readonly ManualResetEventSlim activationDone = new ManualResetEventSlim(true);
            private Stream candidate;
            private RoomPath candidatePath;
            private Guid candidateChallenge;
            private volatile Stream stream;
            private int closed;
            private int leaving;
            private bool admissionSent;
            public Stream Stream { get { return stream; } }
            public RoomPath Path { get; private set; }
            public double? UpgradeTick;
            public double? UpgradeClockSent;
            public bool UpgradeProbed;
            public bool RouteStatusSupported;
            public bool ShortReservationsSupported;
            public bool ShortHistoryPositionSupported;
            public bool ShortLookaheadSupported;
            public bool ShortRecentSupported;
            public bool ShortHistorySupported;
            public volatile bool MemberPlaybackSupported;
            public volatile bool CinemaUndoSupported;
            public double? RelayAdmissionTick;
            public bool RelayOutcomeSent;
            public bool RelayOutcomeStaged;
            public bool AwaitingRouteRoster;
            public bool UpgradeInProgress { get { return !routeReady.IsSet; } }
            public CancellationToken Closed { get { return closedLifetime.Token; } }
            public readonly RoomOutbox Requests = new RoomOutbox();
            public bool Admitted;
            public bool ChatOpening, ChatSubscribed, ChatReady;
            public int ChatCursor, ChatReplayThrough;
            public readonly List<RoomChatEntry> ChatReplay = new List<RoomChatEntry>();
            public bool Leaving { get { return Volatile.Read(ref leaving) != 0; } }

            public Connection(Stream stream, TcpClient client = null, RoomPath path = RoomPath.Unknown)
            {
                this.stream = stream;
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

            public bool Queue(byte[] packet)
            {
                if (Closed.IsCancellationRequested || Leaving)
                    return false;
                if (Requests.QueueControl(packet))
                    return true;
                RoomLog.Write("GUEST_REQUEST_QUEUE_FULL");
                Close();
                return false;
            }

            public bool CommitUpgrade(Stream next, RoomPath path, Guid challenge)
            {
                try
                {
                    lock (sendGate)
                    {
                        if (Volatile.Read(ref closed) != 0 || Leaving || Path != RoomPath.Relay)
                            return false;
                        candidate = next;
                        candidatePath = path;
                        candidateChallenge = challenge;
                        routeReady.Reset();
                        var packet = Wire.UpgradeSignal(Message.UpgradeCommit, challenge);
                        Stream.Write(packet, 0, packet.Length);
                    }
                    // An ECS message can be delayed independently of the room connection.
                    // The host resolves the attempt on ECS or the normal room reader detects a real outage.
                    routeReady.Wait();
                    return Volatile.Read(ref closed) == 0 && Path == path;
                }
                catch (Exception error)
                {
                    if (!Network.IsConnectionError(error))
                        throw;
                    // A failed commit on the active stream is a connection failure, handled by ECS resume.
                    Close();
                    return false;
                }
            }

            public void VerifyUpgrade(Guid challenge)
            {
                Stream next;
                lock (sendGate)
                {
                    if (Volatile.Read(ref closed) != 0 || Leaving)
                        return;
                    if (Path != RoomPath.Relay || candidate == null || candidateChallenge != challenge)
                        throw new InvalidDataException("Unexpected room upgrade barrier.");
                    next = candidate;
                }
                try
                {
                    double tick;
                    using (var deadline = new CancellationTokenSource(UpgradeTimeout))
                    using (deadline.Token.Register(next.Dispose))
                    {
                        WriteUpgradeSignal(next, Message.UpgradeVerify, challenge);
                        Wire.ReadUpgradeSignal(next, Message.UpgradeVerified, challenge);
                        lock (sendGate)
                        {
                            if (Volatile.Read(ref closed) != 0 || Leaving)
                                return;
                            activationDone.Reset();
                        }
                        WriteUpgradeSignal(next, Message.UpgradeActivate, challenge);
                        using (var input = Wire.Read(next))
                        {
                            if ((Message)input.ReadByte() != Message.UpgradeActivated || Wire.ReadId(input) != challenge)
                                throw new InvalidDataException("Unexpected upgrade activation.");
                            tick = Wire.ReadClock(input);
                            Wire.RequireEnd(input);
                        }
                        WriteUpgradeSignal(next, Message.UpgradeAck, challenge);
                        Wire.ReadUpgradeSignal(next, Message.UpgradePromoted, challenge);
                        deadline.Token.ThrowIfCancellationRequested();
                    }
                    Stream previous;
                    lock (sendGate)
                    {
                        if (Volatile.Read(ref closed) != 0)
                            return;
                        previous = stream;
                        stream = next;
                        Path = candidatePath;
                        UpgradeTick = tick;
                        AwaitingRouteRoster = true;
                        candidate = null;
                        routeReady.Set();
                        RoomLog.Write("GUEST_MEMBER_CONNECTED path=" + Path + " upgrade=true");
                    }
                    previous.Dispose();
                }
                catch (Exception error)
                {
                    if (!DirectRoomHost.IsDirectError(error) && !(error is OperationCanceledException))
                        throw;
                    RoomLog.Write("GUEST_UPGRADE_VERIFY_FAILED " + error.GetType().Name);
                    next.Dispose();
                }
                finally
                {
                    activationDone.Set();
                }
            }

            public void RejectUpgrade(Guid challenge)
            {
                lock (sendGate)
                {
                    if (Volatile.Read(ref closed) != 0)
                        return;
                    if (candidate == null || candidateChallenge != challenge || Path != RoomPath.Relay)
                        throw new InvalidDataException("Unexpected upgrade rejection.");
                    candidate.Dispose();
                    candidate = null;
                    routeReady.Set();
                }
            }

            private static void WriteUpgradeSignal(Stream stream, Message message, Guid challenge)
            {
                var packet = Wire.UpgradeSignal(message, challenge);
                stream.Write(packet, 0, packet.Length);
            }

            public void WriteRequests()
            {
                try
                {
                    for (var packet = Requests.Take(); packet != null; packet = Requests.Take())
                    {
                        // Commit and all application writes share sendGate. While the commit is in flight,
                        // the same writer and queue wait for the reader to consume the old stream barrier.
                        while (true)
                        {
                            routeReady.Wait();
                            lock (sendGate)
                            {
                                if (Volatile.Read(ref closed) != 0 || Leaving)
                                    return;
                                if (!routeReady.IsSet)
                                    continue;
                                Stream.Write(packet, 0, packet.Length);
                                break;
                            }
                        }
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
                // Before activation, abandoning the candidate lets the host consume Leave on ECS.
                // Once activation starts, the candidate exchange has its own short deadline.
                activationDone.Wait();
                lock (sendGate)
                {
                    try
                    {
                        if (Volatile.Read(ref closed) != 0 || !admissionSent)
                            return;
                        if (candidate != null)
                            candidate.Dispose();
                        Stream.Write(Leave, 0, Leave.Length);
                        if (Path == RoomPath.Wan)
                            Stream.Flush();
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
                closedLifetime.Cancel();
                Requests.Complete();
                if (client == null)
                    Stream.Dispose();
                else
                    client.Close();
                lock (sendGate)
                {
                    if (candidate != null)
                    {
                        candidate.Dispose();
                        candidate = null;
                    }
                    routeReady.Set();
                }
            }
        }
    }
}
