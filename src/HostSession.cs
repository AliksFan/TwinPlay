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
        private readonly Dictionary<Guid, ChatMember> chatMembers = new Dictionary<Guid, ChatMember>();
        private readonly RoomChatHistory chatHistory = new RoomChatHistory();
        private readonly Action<HostSession, RoomChatEntry> chatReceived;
        private readonly Action<HostSession, Member[]> changed;
        private readonly Action<HostSession, PlaybackState> playbackChanged;
        private readonly Action<HostSession, MemberLatency[]> latenciesChanged;
        private readonly Action<HostSession, AlignmentJob> alignmentRequested;
        private readonly Timer heartbeat;
        private AlignmentSource alignmentSource;
        private RoomViewingState publishedViewing;
        private ShortReservations publishedShortReservations;
        private readonly Action<HostSession, ShortReservations> shortReservationsChanged;
        private readonly Action<HostSession, PlaybackHealthSnapshot> memberPlaybackChanged;
        private bool ended;

        public HostSession(IPAddress address, Guid id, string name, EpisodePlaylist initialEpisodes, PlaybackState initialPlayback,
            Action<HostSession, Member[]> changed,
            Action<HostSession, PlaybackState> playbackChanged, Action<HostSession, MemberLatency[]> latenciesChanged,
            Action<HostSession, AlignmentJob> alignmentRequested, RelayHostTransport relay = null, DirectRoomHost direct = null,
            Action<HostSession, RoomChatEntry> chatReceived = null, RoomSettings settings = null,
            EpisodePlaylist cinemaSeed = null, Action<HostSession, ShortReservations> shortReservationsChanged = null,
            Action<HostSession, PlaybackHealthSnapshot> memberPlaybackChanged = null, Room inheritedViewing = null)
        {
            this.changed = changed;
            this.playbackChanged = playbackChanged;
            this.latenciesChanged = latenciesChanged;
            this.alignmentRequested = alignmentRequested;
            this.chatReceived = chatReceived;
            this.shortReservationsChanged = shortReservationsChanged;
            this.memberPlaybackChanged = memberPlaybackChanged;
            chatMembers.Add(id, new ChatMember(name, 0));
            this.relay = relay;
            this.direct = direct;
            room = inheritedViewing ?? new Room(id, name, initialEpisodes, initialPlayback, settings, cinemaSeed);
            publishedViewing = room.Playback.Viewing;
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
            PublishShortReservations();
            if (listener != null)
                Network.StartWorker(Accept);
            if (direct != null)
                direct.Start(AcceptDirect);
        }

        public void AcceptRelay(Stream stream)
        {
            AcceptStream(stream, RoomPath.Relay, "relay");
        }

        public void AcceptWan(WanRoomStream stream)
        {
            AcceptStream(stream, RoomPath.Wan, stream.Endpoint);
        }

        private void AcceptStream(Stream stream, RoomPath path, string endpoint)
        {
            lock (gate)
            {
                if (ended || connections.Count >= MaxConnections)
                    stream.Dispose();
                else
                    StartPeer(new Peer(this, stream, path, endpoint));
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

        private void PrepareUpgrade(Peer candidate, Guid id, Guid credential)
        {
            Peer original;
            PathUpgrade upgrade;
            byte[] roster;
            byte[] playback;
            lock (gate)
            {
                if (ended || !guests.TryGetValue(id, out original) || original.Path != RoomPath.Relay ||
                    !original.UpgradeProbed || !resumableMembers[id].Authenticates(credential))
                    throw new InvalidDataException("Upgrade requires an active authenticated relay member.");

                upgrade = candidate.TakeUpgrade();
                original.OfferUpgrade(upgrade);
                var members = MembersWithPaths();
                for (int i = 0; i < members.Length; i++)
                    if (members[i].Id == id)
                        members[i] = members[i].WithPath(upgrade.Path);
                roster = Wire.Roster(members, withPath: true, withWan: true);
                playback = Wire.Playback(PlaybackSnapshot(), includeViewing: false);
            }

            // The preview is read on the candidate. Only the original stream can commit its challenge.
            try
            {
                upgrade.Write(Wire.Encode(Message.UpgradeReady, output =>
                {
                    output.Write(upgrade.Challenge.ToByteArray());
                    output.Write((byte)upgrade.Path);
                }));
                upgrade.Write(roster);
                upgrade.Write(playback);
            }
            catch
            {
                lock (gate)
                    original.DropUpgrade(upgrade);
                throw;
            }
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
                    if (resumableMembers.ContainsKey(id))
                        return Message.ResumeRejected;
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

                if (!returning)
                    chatMembers[id] = new ChatMember(name, chatHistory.Count);
                peer.Id = id;
                peer.JoinedAt = PlaybackState.Now;
                guests[id] = peer;
                RoomLog.Write((previous != null ? "HOST_REPLACE " : returning ? "HOST_REATTACH " : "HOST_JOIN ") + peer.Endpoint);
                RoomLog.Write("HOST_MEMBER_PATH path=" + peer.Path + " member=" + id.ToString("N"));
                peer.Queue(resume ? Wire.Encode(Message.RelayResumed) : Wire.Encode(Message.JoinedPlaylist, playlist.Write));
                PublishRoster();
                if (room.Playback != before)
                    PublishPlayback(PlaybackSnapshot(), "availability", peer);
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
                        chatMembers.Remove(peer.Id);
                        room.Leave(peer.Id);
                        RoomLog.Write("HOST_LEFT " + peer.Endpoint);
                    }
                    PublishRoster();
                    if (room.Playback != before)
                        PublishPlayback(PlaybackSnapshot(), "availability");
                    PublishMemberPlayback(PlaybackState.Now);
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
                return resumableMembers.TryGetValue(member.Id, out prior)
                    ? member.WithPath(prior.Path, prior.RelayAttemptsExhausted)
                    : member.WithPath(RoomPath.Radmin);
            }).ToArray();
        }

        // The lock orders room mutations and queued broadcasts. Socket writes run in each peer's writer.
        private void PublishRoster()
        {
            var members = MembersWithPaths();
            byte[] routeStatus = null;
            byte[] pathsWithWan = null;
            byte[] paths = null;
            byte[] legacy = null;
            foreach (var peer in guests.Values)
            {
                if (peer.HasRouteStatus)
                    peer.Queue(routeStatus ?? (routeStatus = Wire.Roster(members, withPath: true, withWan: true,
                        withRouteStatus: true)));
                else if (peer.HasWan)
                    peer.Queue(pathsWithWan ?? (pathsWithWan = Wire.Roster(members, withPath: true, withWan: true)));
                else if (peer.HasPaths)
                    peer.Queue(paths ?? (paths = Wire.Roster(members, withPath: true)));
                else
                    peer.Queue(legacy ?? (legacy = Wire.Roster(members, relay: peer.Resumable)));
            }
            RoomLog.Write("HOST_ROSTER members=" + members.Length);
            changed(this, members);
            PublishShortReservations();
        }

        private void PublishShortReservations()
        {
            var snapshot = room.GetShortReservations();
            if (publishedShortReservations == snapshot)
                return;
            publishedShortReservations = snapshot;
            byte[] packet = null, withRecent = null, withHistoryPosition = null, withLookahead = null;
            foreach (var peer in guests.Values)
                if (peer.ShortLookaheadSupported)
                    peer.Queue(withLookahead ?? (withLookahead = snapshot.Encode(true, true, true)));
                else if (peer.ShortHistoryPositionSupported)
                    peer.Queue(withHistoryPosition ?? (withHistoryPosition = snapshot.Encode(true, true)));
                else if (peer.ShortRecentSupported)
                    peer.Queue(withRecent ?? (withRecent = snapshot.Encode(includeRecent: true)));
                else if (peer.ShortReservationsSupported)
                    peer.Queue(packet ?? (packet = snapshot.Encode()));
            if (shortReservationsChanged != null)
                shortReservationsChanged(this, snapshot);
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
                var packet = Wire.Playback(state, includeViewing: false);
                var now = state.Anchor;
                var latencies = guests.Values.Select(peer => peer.LatencyAt(now)).ToArray();
                var latencyPacket = Wire.Latencies(latencies);
                var ping = Wire.Encode(Message.Ping, output => output.Write(now));
                foreach (var peer in guests.Values)
                {
                    peer.ExpireUpgrade(now);
                    peer.Queue(packet);
                    peer.Queue(latencyPacket);
                    peer.QueuePing(now, ping);
                }
                PublishMemberPlayback(now);
                RoomLog.Write("HOST_SYNC " + state);
                latenciesChanged(this, latencies);
            }
        }

        public void ReportLocalPlayback(PlaybackHealthKey key, PlaybackHealth health)
        {
            lock (gate)
                if (!ended)
                    ReceiveMemberPlayback(room.HostId, key, health);
        }

        private void ReceiveMemberPlayback(Guid id, PlaybackHealthKey key, PlaybackHealth health)
        {
            var now = PlaybackState.Now;
            if (room.ReportPlaybackHealth(id, key, health, now))
                PublishMemberPlayback(now);
        }

        private void PublishMemberPlayback(double now)
        {
            var snapshot = room.GetPlaybackHealth(now);
            byte[] packet = null;
            foreach (var peer in guests.Values)
                if (peer.MemberPlaybackSupported)
                    peer.QueuePlaybackHealth(packet ?? (packet = snapshot.Encode(now)));
            if (memberPlaybackChanged != null)
                memberPlaybackChanged(this, snapshot);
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
                chatMembers.Remove(id);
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
                var before = room.Playback;
                if (ended || !room.SetPlaybackPermission(id, allowed))
                    return;
                Peer peer;
                RoomLog.Write("HOST_PERMISSION peer=" + (guests.TryGetValue(id, out peer) ? peer.Endpoint : "reconnecting") +
                    " allowed=" + allowed);
                PublishRoster();
                if (room.Playback != before)
                    PublishPlayback(PlaybackSnapshot(), "short leader permission");
            }
        }

        public void RequestPlayback(PlaybackAction action, double value, long episodeRun)
        {
            lock (gate)
                ApplyPlayback(room.HostId, action, value, episodeRun, "host");
        }

        public bool SetRoomMode(RoomMode mode, EpisodePlaylist cinemaSeed = null)
        {
            lock (gate)
            {
                if (ended || !room.SetMode(mode, cinemaSeed))
                    return false;
                PublishPlayback(PlaybackSnapshot(), "mode " + mode);
                PublishRoster();
                return true;
            }
        }

        public bool SetShortEndBehavior(ShortEndBehavior behavior)
        {
            lock (gate)
            {
                if (ended || !room.SetShortEndBehavior(behavior))
                    return false;
                PublishPlayback(PlaybackSnapshot(), "short end behavior " + behavior);
                return true;
            }
        }

        public ShortResult MoveShortHistory(long selection, bool forward, long revision, Guid token = default(Guid))
        {
            lock (gate)
                return MoveShortHistory(room.HostId, selection, forward, revision, token);
        }

        private ShortResult MoveShortHistory(Guid member, long selection, bool forward, long revision, Guid token)
        {
            var result = ended ? ShortResult.Unavailable : room.MoveShortHistory(member, selection, forward, revision, token);
            if (result == ShortResult.Applied)
                PublishPlayback(PlaybackSnapshot(), forward ? "short history forward" : "short history back");
            return result;
        }

        public ShortResult PublishShortWork(long selection, ShortWork work, Guid automaticRequestId = default(Guid))
        {
            return PublishShortWork(selection, work, automaticRequestId, null);
        }

        public ShortResult PublishShortWork(long selection, ShortWork work, Guid automaticRequestId, long? revision, Guid token = default(Guid))
        {
            if (work == null)
                throw new ArgumentNullException("work");
            lock (gate)
                return ApplyShortRequest(room.HostId, selection, work, automaticRequestId, revision, excludeRecent: revision.HasValue, token: token);
        }

        public ShortResult FailShortAdvance(long selection, Guid requestId, long? revision = null)
        {
            lock (gate)
                return ApplyShortRequest(room.HostId, selection, null, requestId, revision);
        }

        public void ReserveShortWork(long selection, Guid token, ShortWork work, bool excludeRecent = false, ShortWork[] additional = null)
        {
            lock (gate)
                SetShortReservation(room.HostId, selection, token, work, excludeRecent, additional);
        }

        private void SetShortReservation(Guid member, long selection, Guid token, ShortWork work, bool excludeRecent, ShortWork[] additional)
        {
            if (!ended && room.SetShortReservation(member, selection, token, work, excludeRecent, additional))
                PublishShortReservations();
        }

        public ShortResult UseShortReservation(long selection, Guid token, Guid request, long? revision = null, Guid requestToken = default(Guid))
        {
            lock (gate)
                return UseShortReservation(room.HostId, selection, token, request, revision, excludeRecent: revision.HasValue, requestToken: requestToken);
        }

        private ShortResult UseShortReservation(Guid member, long selection, Guid token, Guid request, long? revision, bool excludeRecent, Guid requestToken)
        {
            var before = room.Playback;
            var result = ended ? ShortResult.Unavailable : room.UseShortReservation(member, selection, token, request, revision, excludeRecent, requestToken);
            if (room.Playback != before)
                PublishPlayback(PlaybackSnapshot(), "short work reserved");
            return result;
        }

        private ShortResult ApplyShortRequest(Guid id, long selection, ShortWork work, Guid request, long? revision,
            bool excludeRecent = false, Guid token = default(Guid))
        {
            if (ended)
                return ShortResult.Unavailable;
            var before = room.Playback;
            var result = work == null ? room.FailShortAdvance(id, selection, request, revision) :
                room.PublishShortWork(id, selection, work, request, revision, excludeRecent, token);
            if (room.Playback != before)
                PublishPlayback(PlaybackSnapshot(), work == null ? "short feed unavailable" : "short work");
            return result;
        }

        public void ReportShortEnd(long selection, long episodeRun, long timeline)
        {
            lock (gate)
                ApplyShortEnd(room.HostId, selection, episodeRun, timeline);
        }

        private void ApplyShortEnd(Guid id, long selection, long episodeRun, long timeline)
        {
            if (!ended && room.ReportShortEnd(id, selection, episodeRun, timeline))
                PublishPlayback(PlaybackSnapshot(), "short end");
        }

        public CinemaResult EditCinema(CinemaCommand command)
        {
            long assignedEntryId;
            return EditCinema(command, out assignedEntryId);
        }

        public CinemaResult EditCinema(CinemaCommand command, out long assignedEntryId)
        {
            lock (gate)
                return EditCinema(room.HostId, command, out assignedEntryId);
        }

        private CinemaResult EditCinema(Guid id, CinemaCommand command, out long assignedEntryId)
        {
            if (ended)
            {
                assignedEntryId = 0;
                return CinemaResult.Unavailable;
            }
            var result = room.EditCinema(id, command, out assignedEntryId);
            if (result == CinemaResult.Applied)
                PublishPlayback(PlaybackSnapshot(), "cinema " + command.Action);
            return result;
        }

        private bool IsCurrent(Peer peer)
        {
            Peer current;
            return !ended && guests.TryGetValue(peer.Id, out current) && current == peer;
        }

        public bool SendChat(Guid token, string text)
        {
            lock (gate)
            {
                if (ended)
                    return false;
                PublishChat(room.HostId, token, RoomChatEntry.Normalize(text));
                return true;
            }
        }

        private void OpenChat(Peer peer, int lastSequence)
        {
            lock (gate)
            {
                if (!IsCurrent(peer))
                    return;
                if (!peer.ChatProbed || peer.ChatOpen || lastSequence < 0 || lastSequence > chatHistory.Count)
                    throw new InvalidDataException("Invalid chat subscription.");
                int cursor = Math.Max(lastSequence, chatMembers[peer.Id].Start);
                peer.OpenChat(chatHistory, cursor);
            }
        }

        private void PublishChat(Guid id, Guid token, string text)
        {
            var member = chatMembers[id];
            if (token == Guid.Empty)
                throw new InvalidDataException("Invalid chat token.");
            if (!member.Tokens.Add(token))
                return;
            var entry = new RoomChatEntry(chatHistory.Count + 1, DateTimeOffset.UtcNow, id, token, member.Name, text);
            chatHistory.Append(entry.Encode());
            foreach (var peer in guests.Values)
                if (peer.ChatOpen)
                    peer.WakeChat();
            if (chatReceived != null)
                chatReceived(this, entry);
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

        private void PublishPlayback(PlaybackState state, string reason, Peer admittedPeer = null)
        {
            bool changedViewing = publishedViewing != state.Viewing;
            var packet = Wire.Playback(state, includeViewing: changedViewing);
            var undoPacket = changedViewing && state.Viewing != null && state.Viewing.Mode == RoomMode.Cinema &&
                state.Viewing.Cinema.RestoredLocalBindings != null && guests.Values.Any(peer => peer.CinemaUndoSupported)
                ? Wire.Playback(state, includeCinemaUndo: true) : null;
            publishedViewing = state.Viewing;
            foreach (var peer in guests.Values)
                peer.Queue(undoPacket != null && peer.CinemaUndoSupported ? undoPacket :
                    peer == admittedPeer && !changedViewing ? Wire.Playback(state) : packet);
            if (alignmentSource != null && !alignmentSource.Matches(state))
            {
                alignmentSource = null;
                foreach (var peer in guests.Values)
                    peer.StopAlignment();
            }
            RoomLog.Write("HOST_PLAYBACK " + reason + " " + state);
            playbackChanged(this, state);
            PublishShortReservations();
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
                chatMembers.Clear();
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

        private sealed class ChatMember
        {
            public readonly string Name;
            public readonly int Start;
            public readonly HashSet<Guid> Tokens = new HashSet<Guid>();

            public ChatMember(string name, int start)
            {
                Name = name;
                Start = start;
            }
        }

        private sealed class ResumableMember
        {
            private readonly byte[] credential;
            public readonly EpisodePlaylist InitialPlaylist;
            public RoomPath Path;
            public bool RelayAttemptsExhausted;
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

        private sealed class PathUpgrade
        {
            public readonly Guid Challenge = Guid.NewGuid();
            public readonly double ExpiresAt = PlaybackState.Now + Network.ReadTimeout / 1000.0;
            public readonly Stream Stream;
            public readonly RoomPath Path;
            public readonly string Endpoint;
            public byte[] Barrier;

            public PathUpgrade(Stream stream, RoomPath path, string endpoint)
            {
                Stream = stream;
                Path = path;
                Endpoint = endpoint;
            }

            public void Write(byte[] packet) { Stream.Write(packet, 0, packet.Length); }

            public double Verify()
            {
                // The relay marker must reach the guest before it can start this exchange.
                using (var deadline = new CancellationTokenSource(14000))
                using (deadline.Token.Register(Stream.Dispose))
                {
                    Wire.ReadUpgradeSignal(Stream, Message.UpgradeVerify, Challenge);
                    Write(Wire.UpgradeSignal(Message.UpgradeVerified, Challenge));
                    Wire.ReadUpgradeSignal(Stream, Message.UpgradeActivate, Challenge);
                    double tick = PlaybackState.Now;
                    Write(Wire.Encode(Message.UpgradeActivated, output =>
                    {
                        output.Write(Challenge.ToByteArray());
                        output.Write(tick);
                    }));
                    Wire.ReadUpgradeSignal(Stream, Message.UpgradeAck, Challenge);
                    deadline.Token.ThrowIfCancellationRequested();
                    Write(Wire.UpgradeSignal(Message.UpgradePromoted, Challenge));
                    return tick;
                }
            }
        }

        private sealed class Peer
        {
            private readonly HostSession host;
            private TcpClient client;
            private readonly bool secureDirect;
            private readonly RoomOutbox outgoing = new RoomOutbox();
            private readonly ManualResetEventSlim switched = new ManualResetEventSlim();
            private Stream stream, retiredStream;
            private PathUpgrade upgrade;
            private int cancelled;
            private double? pingSent;
            private double? lastPong;
            private int roundTrip = MemberLatency.Measuring;
            public double NextAlignment;
            public AlignmentJob Alignment;
            public string Endpoint { get; private set; }
            public RoomPath Path { get; private set; }
            public bool HasPaths { get; private set; }
            public bool ChatProbed { get; private set; }
            public bool ChatOpen { get; private set; }
            public bool HasWan { get; private set; }
            public bool HasRouteStatus { get; private set; }
            public bool ShortReservationsSupported { get; private set; }
            public bool ShortRecentSupported { get; private set; }
            public bool ShortLookaheadSupported { get; private set; }
            private bool ShortHistorySupported { get; set; }
            public bool ShortHistoryPositionSupported { get; private set; }
            public bool MemberPlaybackSupported { get; private set; }
            public bool CinemaUndoSupported { get; private set; }
            public bool UpgradeProbed { get; private set; }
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

            public Peer(HostSession host, Stream stream, RoomPath path, string endpoint)
            {
                this.host = host;
                this.stream = stream;
                Path = path;
                Endpoint = endpoint;
            }

            private void ReplyShortResult(Guid token, ShortResult result)
            {
                Queue(Wire.Encode(Message.ShortResult, output =>
                {
                    output.Write(token.ToByteArray());
                    output.Write((byte)result);
                }));
            }

            public void Queue(byte[] packet)
            {
                if (!outgoing.QueueControl(packet))
                    Cancel();
            }

            public void QueuePlaybackHealth(byte[] packet)
            {
                outgoing.QueuePlaybackHealth(packet);
            }

            public PathUpgrade TakeUpgrade()
            {
                var candidate = new PathUpgrade(stream, Path, Endpoint);
                stream = null;
                client = null; // The authenticated stream owns the TCP socket.
                return candidate;
            }

            public void OfferUpgrade(PathUpgrade candidate)
            {
                DropUpgrade(upgrade);
                upgrade = candidate;
            }

            public void DropUpgrade(PathUpgrade candidate)
            {
                if (candidate != null && upgrade == candidate && candidate.Barrier == null)
                {
                    upgrade = null;
                    candidate.Stream.Dispose();
                }
            }

            public void ExpireUpgrade(double now)
            {
                if (upgrade != null && upgrade.ExpiresAt <= now)
                    DropUpgrade(upgrade);
            }

            private void CommitUpgrade(Guid challenge)
            {
                lock (host.gate)
                {
                    if (!host.IsCurrent(this))
                        return;
                    ExpireUpgrade(PlaybackState.Now);
                    if (Path != RoomPath.Relay || upgrade == null || upgrade.Challenge != challenge || upgrade.Barrier != null)
                    {
                        Queue(Wire.UpgradeSignal(Message.UpgradeRejected, challenge));
                        return;
                    }
                    // The writer drains old replies up to the barrier. Future packets stay
                    // queued until the candidate verifies or the writer rolls back to ECS.
                    switched.Reset();
                    upgrade.Barrier = Wire.UpgradeSignal(Message.UpgradeBarrier, challenge);
                    Queue(upgrade.Barrier);
                }
            }

            private void SwitchAfter(byte[] packet)
            {
                PathUpgrade next;
                lock (host.gate)
                {
                    if (upgrade == null || !ReferenceEquals(packet, upgrade.Barrier))
                        return;
                    next = upgrade;
                }
                double tick;
                try
                {
                    tick = next.Verify();
                }
                catch (Exception error)
                {
                    if (!DirectRoomHost.IsDirectError(error) && !(error is OperationCanceledException))
                        throw;
                    lock (host.gate)
                        if (upgrade == next)
                            upgrade = null;
                    next.Stream.Dispose();
                    if (Volatile.Read(ref cancelled) == 0)
                    {
                        RoomLog.Write("HOST_UPGRADE_ROLLBACK path=" + next.Path + " " + error.GetType().Name);
                        WritePacket(Wire.UpgradeSignal(Message.UpgradeRejected, next.Challenge));
                    }
                    switched.Set();
                    return;
                }
                lock (host.gate)
                {
                    if (upgrade != next)
                        return;
                    retiredStream = stream;
                    stream = next.Stream;
                    Endpoint = next.Endpoint;
                    Path = next.Path;
                    upgrade = null;
                    if (host.IsCurrent(this))
                    {
                        var member = host.resumableMembers[Id];
                        member.Path = Path;
                        member.RelayAttemptsExhausted = false;
                        host.PublishRoster();
                        QueuePing(tick, Wire.Encode(Message.Ping, output => output.Write(tick)));
                    }
                    RoomLog.Write("HOST_MEMBER_PATH path=" + Path + " member=" + Id.ToString("N") + " upgrade=true");
                    switched.Set();
                }
            }

            public bool QueueImages(byte[][][] packets)
            {
                return outgoing.QueueImages(packets);
            }

            public void OpenChat(RoomChatHistory history, int cursor)
            {
                ChatOpen = true;
                Queue(Wire.Encode(Message.ChatReady, output =>
                {
                    output.Write(cursor);
                    output.Write(history.Count);
                }));
                outgoing.StartChat(history, cursor);
            }

            public void WakeChat() { outgoing.WakeChat(); }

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
                if (upgrade != null)
                    upgrade.Stream.Dispose();
                StopAlignment();
                Queue(packet);
                outgoing.Complete();
            }

            public void Cancel()
            {
                lock (host.gate)
                {
                    if (Interlocked.Exchange(ref cancelled, 1) != 0)
                        return;
                    StopAlignment();
                    if (client != null)
                        client.Close();
                    if (stream != null)
                        stream.Dispose();
                    CloseRetiredStream();
                    if (upgrade != null)
                    {
                        upgrade.Stream.Dispose();
                        upgrade = null;
                    }
                    switched.Set();
                    outgoing.Complete();
                }
            }

            private void CloseRetiredStream()
            {
                var old = Interlocked.Exchange(ref retiredStream, null);
                if (old != null)
                    old.Dispose();
            }

            private BinaryReader ReadRoomPacket()
            {
                while (true)
                {
                    var active = stream;
                    try
                    {
                        var packet = Wire.Read(active);
                        if (active == stream)
                            CloseRetiredStream();
                        return packet;
                    }
                    catch (Exception error)
                    {
                        if (!Network.IsConnectionError(error))
                            throw;
                        bool pending;
                        lock (host.gate)
                            pending = upgrade != null && upgrade.Barrier != null;
                        if (pending)
                            switched.Wait();
                        if (active == stream)
                            throw;
                        // The guest has consumed the old barrier and closed ECS. Continue on
                        // the candidate with the same peer, including its existing outbox.
                    }
                }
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
                        if (message == Message.UpgradeHello && (secureDirect || Path == RoomPath.Wan))
                        {
                            if (!Wire.IsCompatible(hello))
                                return;
                            var memberId = Wire.ReadId(hello);
                            var memberCredential = Wire.ReadId(hello);
                            Wire.RequireEnd(hello);
                            Network.SetStreamTimeouts(stream, Network.ReadTimeout);
                            host.PrepareUpgrade(this, memberId, memberCredential);
                            return;
                        }
                        if (secureDirect || Path == RoomPath.Wan)
                            throw new InvalidDataException("Direct room streams require an upgrade.");
                        HasPaths = message == Message.RoomHello && Resumable;
                        if (!HasPaths && message != (Resumable ? Message.RelayHello : Message.Hello))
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
                        if (HasPaths && hello.BaseStream.Position < hello.BaseStream.Length)
                        {
                            if (hello.ReadByte() != 1)
                                throw new InvalidDataException("Invalid room capability.");
                            HasWan = true;
                        }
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
                        using (var input = ReadRoomPacket())
                        {
                            var message = (Message)input.ReadByte();
                            if (message == Message.UpgradeCommit && UpgradeProbed)
                            {
                                var challenge = Wire.ReadId(input);
                                Wire.RequireEnd(input);
                                CommitUpgrade(challenge);
                                continue;
                            }
                            if (message == Message.RelayAttemptsExhausted && HasRouteStatus)
                            {
                                var tick = Wire.ReadClock(input);
                                Wire.RequireEnd(input);
                                lock (host.gate)
                                {
                                    ResumableMember member;
                                    if (host.IsCurrent(this) && Path == RoomPath.Relay && tick == JoinedAt &&
                                        host.resumableMembers.TryGetValue(Id, out member) && !member.RelayAttemptsExhausted)
                                    {
                                        member.RelayAttemptsExhausted = true;
                                        host.PublishRoster();
                                    }
                                }
                                continue;
                            }
                            if (message == Message.MemberPlaybackReport && MemberPlaybackSupported)
                            {
                                var key = PlaybackHealthKey.Read(input);
                                var health = PlaybackHealthSnapshot.ReadHealth(input);
                                Wire.RequireEnd(input);
                                lock (host.gate)
                                    if (host.IsCurrent(this))
                                        host.ReceiveMemberPlayback(Id, key, health);
                                continue;
                            }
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
                            if (message == Message.CinemaEdit)
                            {
                                var token = Wire.ReadId(input);
                                var command = CinemaCommand.Read(input);
                                Wire.RequireEnd(input);
                                if (token == Guid.Empty)
                                    throw new InvalidDataException("Invalid cinema request token.");
                                lock (host.gate)
                                {
                                    if (!host.IsCurrent(this))
                                        continue;
                                    long assignedEntryId = 0;
                                    var result = command.Action == CinemaAction.UndoLayout && !CinemaUndoSupported
                                        ? CinemaResult.Unavailable : host.EditCinema(Id, command, out assignedEntryId);
                                    Queue(Wire.Encode(Message.CinemaEdited, output =>
                                    {
                                        output.Write(token.ToByteArray());
                                        output.Write((byte)result);
                                        output.Write(assignedEntryId);
                                    }));
                                }
                                continue;
                            }
                            if (message == Message.ShortReserve && ShortReservationsSupported)
                            {
                                long selection = Wire.ReadSequence(input);
                                var token = Wire.ReadId(input);
                                var work = input.ReadBoolean() ? ShortWork.Read(input) : null;
                                var extra = ShortLookaheadSupported && input.BaseStream.Position < input.BaseStream.Length
                                    ? ShortReservations.ReadWorks(input, work == null ? 0 : ShortReservations.AdditionalLimit) : null;
                                Wire.RequireEnd(input);
                                if (token == Guid.Empty)
                                    throw new InvalidDataException("Invalid short reservation token.");
                                lock (host.gate)
                                    if (host.IsCurrent(this))
                                        host.SetShortReservation(Id, selection, token, work, ShortRecentSupported, extra);
                                continue;
                            }
                            if (message == Message.ShortNavigate && ShortHistorySupported)
                            {
                                var token = Wire.ReadId(input);
                                long selection = Wire.ReadSequence(input);
                                bool forward = input.ReadBoolean();
                                long revision = Wire.ReadSequence(input);
                                Wire.RequireEnd(input);
                                if (token == Guid.Empty)
                                    throw new InvalidDataException("Invalid short-history request token.");
                                lock (host.gate)
                                    if (host.IsCurrent(this))
                                        ReplyShortResult(token, host.MoveShortHistory(Id, selection, forward, revision, token));
                                continue;
                            }
                            if (message == Message.ShortPublish || message == Message.ShortFailed ||
                                message == Message.ShortUseReservation && ShortReservationsSupported)
                            {
                                var token = Wire.ReadId(input);
                                long selection = Wire.ReadSequence(input);
                                var request = Wire.ReadId(input);
                                var work = message == Message.ShortPublish ? ShortWork.Read(input) : null;
                                var reservation = message == Message.ShortUseReservation ? Wire.ReadId(input) : Guid.Empty;
                                // A request already queued during capability discovery can still use the original layout.
                                long? revision = ShortHistorySupported && input.BaseStream.Position < input.BaseStream.Length
                                    ? (long?)Wire.ReadSequence(input) : null;
                                Wire.RequireEnd(input);
                                if (token == Guid.Empty || message == Message.ShortUseReservation && reservation == Guid.Empty)
                                    throw new InvalidDataException("Invalid short-video request token.");
                                lock (host.gate)
                                {
                                    if (!host.IsCurrent(this))
                                        continue;
                                    var result = reservation == Guid.Empty ?
                                        host.ApplyShortRequest(Id, selection, work, request, revision, ShortRecentSupported, token) :
                                        host.UseShortReservation(Id, selection, reservation, request, revision, ShortRecentSupported, token);
                                    ReplyShortResult(token, result);
                                }
                                continue;
                            }
                            if (message == Message.ShortEnded)
                            {
                                long selection = Wire.ReadSequence(input);
                                long episodeRun = Wire.ReadSequence(input);
                                long timeline = Wire.ReadSequence(input);
                                Wire.RequireEnd(input);
                                lock (host.gate)
                                    if (host.IsCurrent(this))
                                        host.ApplyShortEnd(Id, selection, episodeRun, timeline);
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
                                    if (host.IsCurrent(this) && !outgoing.IsCompleted)
                                    {
                                        if (sent == RoomChatEntry.CapabilityProbe)
                                            ChatProbed = true;
                                        if (sent == Wire.UpgradeProbe && HasPaths && Path == RoomPath.Relay)
                                        {
                                            UpgradeProbed = true;
                                            HasWan = true;
                                        }
                                        if (sent == Wire.RouteStatusProbe && HasPaths)
                                            HasRouteStatus = true;
                                        if (sent == Wire.ShortReservationProbe)
                                            ShortReservationsSupported = true;
                                        if (sent == Wire.MemberPlaybackProbe)
                                            MemberPlaybackSupported = true;
                                        if (sent == Wire.ShortHistoryProbe)
                                            ShortHistorySupported = true;
                                        if (sent == Wire.ShortRecentProbe && ShortReservationsSupported)
                                            ShortRecentSupported = true;
                                        if (sent == Wire.ShortHistoryPositionProbe && ShortRecentSupported)
                                            ShortHistoryPositionSupported = true;
                                        if (sent == Wire.ShortLookaheadProbe && ShortHistoryPositionSupported)
                                            ShortLookaheadSupported = true;
                                        if (sent == Wire.CinemaUndoProbe)
                                            CinemaUndoSupported = true;
                                        Queue(Wire.Encode(Message.ClockReply, output =>
                                        {
                                            output.Write(sent);
                                            output.Write(sent == RoomChatEntry.CapabilityProbe
                                                ? RoomChatEntry.CapabilityReply : sent == Wire.UpgradeProbe && UpgradeProbed
                                                    ? Wire.UpgradeCapability : sent == Wire.RouteStatusProbe && HasRouteStatus
                                                        ? Wire.RouteStatusCapability : sent == Wire.ShortReservationProbe
                                                            ? Wire.ShortReservationCapability : sent == Wire.MemberPlaybackProbe
                                                                ? Wire.MemberPlaybackCapability : sent == Wire.ShortHistoryProbe
                                                                    ? Wire.ShortHistoryCapability : sent == Wire.ShortRecentProbe && ShortRecentSupported
                                                                        ? Wire.ShortRecentCapability : sent == Wire.ShortHistoryPositionProbe && ShortHistoryPositionSupported
                                                                            ? Wire.ShortHistoryPositionCapability : sent == Wire.CinemaUndoProbe
                                                                                ? Wire.CinemaUndoCapability : sent == Wire.ShortLookaheadProbe && ShortLookaheadSupported
                                                                                    ? Wire.ShortLookaheadCapability : PlaybackState.Now);
                                        }));
                                        if (sent == Wire.MemberPlaybackProbe)
                                        {
                                            var now = PlaybackState.Now;
                                            QueuePlaybackHealth(host.room.GetPlaybackHealth(now).Encode(now));
                                        }
                                        if (sent == Wire.ShortReservationProbe || sent == Wire.ShortRecentProbe && ShortRecentSupported ||
                                            sent == Wire.ShortHistoryPositionProbe && ShortHistoryPositionSupported ||
                                            sent == Wire.ShortLookaheadProbe && ShortLookaheadSupported)
                                            Queue(host.room.GetShortReservations().Encode(ShortRecentSupported, ShortHistoryPositionSupported, ShortLookaheadSupported));
                                        if (sent == Wire.RouteStatusProbe && HasRouteStatus)
                                            Queue(Wire.Roster(host.MembersWithPaths(), withPath: true, withWan: true,
                                                withRouteStatus: true));
                                        else if (sent == Wire.UpgradeProbe && UpgradeProbed && !HasRouteStatus)
                                            Queue(Wire.Roster(host.MembersWithPaths(), withPath: true, withWan: true));
                                    }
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
                            if (message == Message.ChatOpen)
                            {
                                int lastSequence = input.ReadInt32();
                                Wire.RequireEnd(input);
                                host.OpenChat(this, lastSequence);
                                continue;
                            }
                            if (message == Message.ChatSubmit)
                            {
                                if (!ChatOpen)
                                    throw new InvalidDataException("Chat subscription required.");
                                var token = Wire.ReadId(input);
                                string text;
                                try { text = RoomChatEntry.Normalize(input.ReadString()); }
                                catch (ArgumentException) { throw new InvalidDataException("Invalid chat text."); }
                                Wire.RequireEnd(input);
                                lock (host.gate)
                                    if (host.IsCurrent(this))
                                        host.PublishChat(Id, token, text);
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
                    {
                        WritePacket(packet);
                        if (packet[sizeof(int)] == (byte)Message.UpgradeBarrier)
                            SwitchAfter(packet);
                    }
                    if (Volatile.Read(ref cancelled) == 0)
                    {
                        if (Path == RoomPath.Wan)
                            stream.Flush();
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
