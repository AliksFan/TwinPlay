using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TwinPlay
{
    internal enum Message : byte
    {
        Hello = 1, Roster, Leave, Ended, Full, Ping, Pong, Incompatible,
        PlaybackRequest, PlaybackState, ClockRequest, ClockReply, MemberLatencies,
        EpisodePlaylist, VideoEnded, ComparisonHeader, ComparisonChunk,
        AlignmentSource, AlignmentRequest, AlignmentCancel, AlignmentStatus,
        JoinedPlaylist, PlaylistRequest, PlaylistReply,
        RelayHello, RelayResumed, RelayRoster, ResumeRejected, RoomHello, RoomRoster,
        ChatOpen = 31, ChatReady, ChatSubmit, ChatEntry,
        UpgradeHello, UpgradeReady, UpgradeCommit, UpgradeBarrier, UpgradeRejected,
        UpgradeVerify, UpgradeVerified, UpgradeActivate, UpgradeActivated, UpgradeAck, UpgradePromoted,
        RoomRouteRoster, RelayAttemptsExhausted, CinemaEdit, CinemaEdited, ShortPublish, ShortFailed, ShortEnded, ShortResult,
        ShortReserve, ShortReservations, ShortUseReservation, MemberPlaybackReport, MemberPlaybackSnapshot, ShortNavigate,
        CinemaUndoPlayback = 64
    }

    internal static class Wire
    {
        private const int Version = 13;
        // Old hosts echo the request as an ordinary clock sample.
        public const double UpgradeProbe = -48170322;
        public const double UpgradeCapability = -48170323;
        public const double RouteStatusProbe = -48170324;
        public const double RouteStatusCapability = -48170325;
        public const double ShortReservationProbe = -48170326;
        public const double ShortReservationCapability = -48170327;
        public const double MemberPlaybackProbe = -48170328;
        public const double MemberPlaybackCapability = -48170329;
        public const double ShortHistoryProbe = -48170330;
        public const double ShortHistoryCapability = -48170331;
        public const double ShortRecentProbe = -48170332;
        public const double ShortRecentCapability = -48170333;
        public const double ShortHistoryPositionProbe = -48170334;
        public const double ShortHistoryPositionCapability = -48170335;
        public const double ShortLookaheadProbe = -48170342;
        public const double ShortLookaheadCapability = -48170343;
        public const double CinemaUndoProbe = -48170340;
        public const double CinemaUndoCapability = -48170341;
        private const int MaxPayload = 4096;
        // A Bangumi entry occupies 19 bytes, including the episode and season IDs.
        private const int MaxPlaylistPayload = 19 * EpisodePlaylist.MaxSlots + 36;
        private const int MaxPlaybackPayload = 27 * EpisodePlaylist.MaxSlots + 512;
        private const int MaxCinemaUndoPayload = MaxPlaybackPayload + 16 * EpisodePlaylist.MaxSlots + sizeof(ushort);
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        public static byte[] Encode(Message message, Action<BinaryWriter> content = null)
        {
            using (var buffer = new MemoryStream())
            using (var output = new BinaryWriter(buffer, Utf8))
            {
                output.Write(0);
                output.Write((byte)message);
                if (content != null)
                    content(output);
                int length = checked((int)buffer.Length - sizeof(int));
                if (length > PayloadLimit(message))
                    throw new InvalidDataException("Packet exceeds its size limit.");
                buffer.Position = 0;
                output.Write(length);
                return buffer.ToArray();
            }
        }

        public static BinaryReader Read(Stream stream)
        {
            using (var input = new BinaryReader(stream, Utf8, true))
            {
                int length = input.ReadInt32();
                if (length < 1 || length > MaxCinemaUndoPayload)
                    throw new InvalidDataException("Invalid packet length.");
                byte message = input.ReadByte();
                if (length > PayloadLimit((Message)message))
                    throw new InvalidDataException("Invalid packet length for this message.");
                var bytes = new byte[length];
                bytes[0] = message;
                for (int offset = 1; offset < length;)
                {
                    int read = input.Read(bytes, offset, length - offset);
                    if (read == 0)
                        throw new EndOfStreamException();
                    offset += read;
                }
                return new BinaryReader(new MemoryStream(bytes, false), Utf8);
            }
        }

        private static int PayloadLimit(Message message)
        {
            if (message == Message.CinemaUndoPlayback)
                return MaxCinemaUndoPayload;
            if (message == Message.PlaybackState || message == Message.CinemaEdit)
                return MaxPlaybackPayload;
            return message == Message.EpisodePlaylist || message == Message.PlaylistReply || message == Message.JoinedPlaylist
                ? MaxPlaylistPayload : MaxPayload;
        }

        public static void RequireEnd(BinaryReader input)
        {
            if (input.BaseStream.Position != input.BaseStream.Length)
                throw new InvalidDataException("Unexpected packet data.");
        }

        public static byte[] Hello(Guid id, string name)
        {
            return Encode(Message.Hello, output =>
            {
                output.Write(Version);
                output.Write(id.ToByteArray());
                output.Write(name);
            });
        }

        public static byte[] RelayHello(Guid id, string name, Guid credential, bool resume, bool withPath = false, bool withWan = false)
        {
            return Encode(withPath ? Message.RoomHello : Message.RelayHello, output =>
            {
                output.Write(Version);
                output.Write(id.ToByteArray());
                output.Write(name);
                output.Write(credential.ToByteArray());
                output.Write(resume);
                if (withWan)
                    output.Write((byte)1);
            });
        }

        public static bool IsCompatible(BinaryReader input)
        {
            return input.ReadInt32() == Version;
        }

        public static byte[] UpgradeHello(Guid id, Guid credential)
        {
            return Encode(Message.UpgradeHello, output =>
            {
                output.Write(Version);
                output.Write(id.ToByteArray());
                output.Write(credential.ToByteArray());
            });
        }

        public static byte[] UpgradeSignal(Message message, Guid challenge)
        {
            return Encode(message, output => output.Write(challenge.ToByteArray()));
        }

        public static void ReadUpgradeSignal(Stream stream, Message expected, Guid challenge)
        {
            using (var input = Read(stream))
            {
                if ((Message)input.ReadByte() != expected || ReadId(input) != challenge)
                    throw new InvalidDataException("Unexpected upgrade confirmation.");
                RequireEnd(input);
            }
        }

        public static Guid ReadId(BinaryReader input)
        {
            return new Guid(input.ReadBytes(16));
        }

        public static byte[] Roster(Member[] members, bool relay = false, bool withPath = false, bool withWan = false,
            bool withRouteStatus = false)
        {
            var message = withRouteStatus ? Message.RoomRouteRoster :
                withPath ? Message.RoomRoster : relay ? Message.RelayRoster : Message.Roster;
            return Encode(message, output =>
            {
                output.Write((byte)members.Length);
                foreach (var member in members)
                {
                    output.Write(member.Id.ToByteArray());
                    output.Write(member.Name);
                    output.Write(member.IsHost);
                    output.Write(member.CanControlPlayback);
                    output.Write(member.CanSharePlaylist);
                    member.CurrentSource.Write(output);
                    if (relay || withPath)
                        output.Write(member.IsReconnecting);
                    if (withPath)
                        output.Write((byte)(member.Path == RoomPath.Wan && !withWan ? RoomPath.Relay : member.Path));
                    if (withRouteStatus)
                        output.Write(member.RelayAttemptsExhausted);
                }
            });
        }

        public static Member[] ReadRoster(BinaryReader input, Guid self, bool relay = false, bool withPath = false,
            bool withRouteStatus = false)
        {
            int count = input.ReadByte();
            if (count < 2 || count > Room.Capacity)
                throw new InvalidDataException("Invalid member count.");

            var members = new Member[count];
            var ids = new HashSet<Guid>();
            for (int i = 0; i < count; i++)
            {
                var id = ReadId(input);
                var name = Member.ValidateName(input.ReadString());
                bool isHost = input.ReadBoolean();
                bool canControl = input.ReadBoolean();
                if (id == Guid.Empty || !ids.Add(id) || isHost != (i == 0) || (isHost && (id == self || !canControl)))
                    throw new InvalidDataException("Invalid roster identity.");
                bool canShare = input.ReadBoolean();
                var current = EpisodeReference.Read(input);
                if (current.IsShareable && !canShare)
                    throw new InvalidDataException("Invalid current source.");
                bool reconnecting = (relay || withPath) && input.ReadBoolean();
                if (reconnecting && (isHost || id == self))
                    throw new InvalidDataException("Invalid reconnecting member.");
                var path = withPath ? (RoomPath)input.ReadByte() : RoomPath.Unknown;
                if (withPath && (isHost ? path != RoomPath.Host : path < RoomPath.Loopback || path > RoomPath.Wan))
                    throw new InvalidDataException("Invalid member path.");
                bool exhausted = withRouteStatus && input.ReadBoolean();
                if (exhausted && path != RoomPath.Relay)
                    throw new InvalidDataException("Invalid relay attempt outcome.");
                members[i] = new Member(id, name, isHost, canControl, current, canShare, reconnecting, path, exhausted);
            }
            if (!ids.Contains(self))
                throw new InvalidDataException("Guest missing from roster.");
            RequireEnd(input);
            return members;
        }

        public static byte[] PlaybackRequest(PlaybackAction action, double value, long episodeRun)
        {
            return Encode(Message.PlaybackRequest, output =>
            {
                output.Write((byte)action);
                output.Write(episodeRun);
                switch (action)
                {
                    case PlaybackAction.Seek:
                    case PlaybackAction.SetRate:
                    case PlaybackAction.SetSkipIntroSeconds:
                    case PlaybackAction.SeekRelative:
                        output.Write(value);
                        break;
                    case PlaybackAction.SwitchEpisode:
                    case PlaybackAction.PreviousEpisode:
                    case PlaybackAction.NextEpisode:
                        output.Write((ushort)value);
                        break;
                    case PlaybackAction.SetAutoAdvance:
                        output.Write(value == 1);
                        break;
                }
            });
        }

        public static PlaybackAction ReadPlaybackRequest(BinaryReader input, out double value, out long episodeRun)
        {
            var action = (PlaybackAction)input.ReadByte();
            episodeRun = ReadSequence(input);
            value = 0;
            switch (action)
            {
                case PlaybackAction.Play:
                case PlaybackAction.Pause:
                case PlaybackAction.SkipIntro:
                    break;
                case PlaybackAction.Seek:
                    value = input.ReadDouble();
                    if (!PlaybackState.IsValidPosition(value))
                        throw new InvalidDataException("Invalid seek position.");
                    break;
                case PlaybackAction.SwitchEpisode:
                case PlaybackAction.PreviousEpisode:
                case PlaybackAction.NextEpisode:
                    value = ReadSlot(input);
                    break;
                case PlaybackAction.SetRate:
                    value = input.ReadDouble();
                    if (!PlaybackState.IsValidRate(value))
                        throw new InvalidDataException("Invalid playback rate.");
                    break;
                case PlaybackAction.SetSkipIntroSeconds:
                    value = input.ReadDouble();
                    if (!PlaybackState.IsValidSkipIntroSeconds(value))
                        throw new InvalidDataException("Invalid skip intro duration.");
                    break;
                case PlaybackAction.SeekRelative:
                    value = input.ReadDouble();
                    if (value != -5 && value != 5)
                        throw new InvalidDataException("Invalid relative seek.");
                    break;
                case PlaybackAction.SetAutoAdvance:
                    value = input.ReadBoolean() ? 1 : 0;
                    break;
                default:
                    throw new InvalidDataException("Invalid playback action.");
            }
            RequireEnd(input);
            return action;
        }

        public static byte[] Playlist(EpisodePlaylist episodes)
        {
            return Encode(Message.EpisodePlaylist, output => episodes.Write(output));
        }

        public static byte[] PlaylistRequest(Guid request, Guid donor)
        {
            return Encode(Message.PlaylistRequest, output =>
            {
                output.Write(request.ToByteArray());
                output.Write(donor.ToByteArray());
            });
        }

        public static byte[] PlaylistReply(Guid request, EpisodePlaylist playlist)
        {
            return Encode(Message.PlaylistReply, output =>
            {
                output.Write(request.ToByteArray());
                output.Write(playlist != null);
                if (playlist != null)
                    playlist.PublicOnly().Write(output);
            });
        }

        public static byte[] VideoEnded(long timeline)
        {
            return Encode(Message.VideoEnded, output => output.Write(timeline));
        }

        public static long ReadSequence(BinaryReader input)
        {
            var value = input.ReadInt64();
            if (value < 0)
                throw new InvalidDataException("Invalid playback sequence.");
            return value;
        }

        private static int ReadSlot(BinaryReader input)
        {
            int value = input.ReadUInt16();
            if (value < 1 || value > EpisodePlaylist.MaxSlots)
                throw new InvalidDataException("Invalid episode slot.");
            return value;
        }

        public static byte[] Playback(PlaybackState state, bool includeViewing = true, bool includeCinemaUndo = false)
        {
            var restored = includeCinemaUndo ? state.Viewing.Cinema.RestoredLocalBindings : null;
            return Encode(restored == null ? Message.PlaybackState : Message.CinemaUndoPlayback, output =>
            {
                output.Write(state.Revision);
                output.Write(state.Playing);
                output.Write(state.Position);
                output.Write(state.Anchor);
                output.Write((ushort)state.Slot);
                output.Write(state.EpisodeRun);
                output.Write(state.Timeline);
                output.Write(state.AutoAdvance);
                output.Write((ushort)state.LastSlot);
                output.Write(state.Rate);
                output.Write(state.SkipIntroSeconds);
                output.Write((ushort)state.PreviousSlot);
                output.Write((ushort)state.NextSlot);
                if (includeViewing && state.Viewing != null)
                    state.Viewing.Write(output);
                if (restored != null)
                {
                    output.Write((ushort)restored.Count);
                    foreach (var pair in restored)
                    {
                        output.Write(pair.Key);
                        output.Write(pair.Value);
                    }
                }
            });
        }

        public static PlaybackState ReadPlayback(BinaryReader input, bool includesCinemaUndo = false)
        {
            var state = new PlaybackState(ReadSequence(input), input.ReadBoolean(), input.ReadDouble(), ReadClock(input),
                ReadSlot(input), ReadSequence(input), ReadSequence(input), input.ReadBoolean(), ReadSlot(input),
                input.ReadDouble(), input.ReadInt32(), input.ReadUInt16(), input.ReadUInt16());
            if (!PlaybackState.IsValidPosition(state.Position) || state.Slot > state.LastSlot ||
                state.PreviousSlot >= state.Slot ||
                (state.NextSlot != 0 && (state.NextSlot <= state.Slot || state.NextSlot > state.LastSlot)) ||
                !PlaybackState.IsValidRate(state.Rate) || !PlaybackState.IsValidSkipIntroSeconds(state.SkipIntroSeconds) ||
                state.EpisodeRun > state.Timeline || state.Timeline > state.Revision)
                throw new InvalidDataException("Invalid playback state.");
            if (input.BaseStream.Position < input.BaseStream.Length)
                state = state.WithViewing(RoomViewingState.Read(input, state));
            if (includesCinemaUndo)
            {
                if (state.Viewing == null || state.Viewing.Mode != RoomMode.Cinema)
                    throw new InvalidDataException("Cinema undo requires a cinema snapshot.");
                state = state.WithViewing(state.Viewing.WithCinema(state.Viewing.Cinema.ReadRestoredLocalBindings(input)));
            }
            RequireEnd(input);
            return state;
        }

        public static byte[] Latencies(MemberLatency[] latencies)
        {
            return Encode(Message.MemberLatencies, output =>
            {
                output.Write((byte)latencies.Length);
                foreach (var latency in latencies)
                {
                    output.Write(latency.Id.ToByteArray());
                    output.Write(latency.Milliseconds);
                }
            });
        }

        public static MemberLatency[] ReadLatencies(BinaryReader input)
        {
            int count = input.ReadByte();
            if (count >= Room.Capacity)
                throw new InvalidDataException("Invalid latency count.");
            var latencies = new MemberLatency[count];
            var ids = new HashSet<Guid>();
            for (int i = 0; i < count; i++)
            {
                var id = ReadId(input);
                var milliseconds = input.ReadInt32();
                if (id == Guid.Empty || !ids.Add(id) || milliseconds < MemberLatency.Waiting || milliseconds > Network.ReadTimeout)
                    throw new InvalidDataException("Invalid member latency.");
                latencies[i] = new MemberLatency(id, milliseconds);
            }
            RequireEnd(input);
            return latencies;
        }

        public static double ReadClock(BinaryReader input)
        {
            var timestamp = input.ReadDouble();
            if (double.IsNaN(timestamp) || double.IsInfinity(timestamp))
                throw new InvalidDataException("Invalid clock sample.");
            return timestamp;
        }
    }
}
