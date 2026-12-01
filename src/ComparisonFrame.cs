using System;
using System.IO;
using System.Threading;

namespace TwinPlay
{
    // This opaque identity stays fixed until the host changes its current source or offset.
    internal sealed class AlignmentSource
    {
        public readonly Guid Id;
        public readonly long EpisodeRun;
        public readonly int Slot;

        public AlignmentSource(Guid id, long episodeRun, int slot)
        {
            Id = id;
            EpisodeRun = episodeRun;
            Slot = slot;
        }

        public bool Matches(PlaybackState state)
        {
            return state != null && state.EpisodeRun == EpisodeRun && state.Slot == Slot;
        }

        public bool SameAs(AlignmentSource other)
        {
            return other != null && Id == other.Id && EpisodeRun == other.EpisodeRun && Slot == other.Slot;
        }

        public void Write(BinaryWriter output)
        {
            output.Write(Id.ToByteArray());
            output.Write(EpisodeRun);
            output.Write((ushort)Slot);
        }

        public static AlignmentSource Read(BinaryReader input)
        {
            var result = new AlignmentSource(Wire.ReadId(input), Wire.ReadSequence(input), input.ReadUInt16());
            if (result.Slot < 1 || result.Slot > EpisodePlaylist.MaxSlots)
                throw new InvalidDataException("Invalid alignment source.");
            return result;
        }
    }

    internal sealed class AlignmentRequest
    {
        public readonly Guid Id;
        public readonly AlignmentSource Source;

        public AlignmentRequest(Guid id, AlignmentSource source)
        {
            Id = id;
            Source = source;
        }

        public byte[] Encode()
        {
            return Wire.Encode(Message.AlignmentRequest, output =>
            {
                output.Write(Id.ToByteArray());
                Source.Write(output);
            });
        }

        public static AlignmentRequest Read(BinaryReader input)
        {
            var request = new AlignmentRequest(Wire.ReadId(input), AlignmentSource.Read(input));
            Wire.RequireEnd(input);
            if (request.Id == Guid.Empty || request.Source.Id == Guid.Empty)
                throw new InvalidDataException("Invalid alignment request.");
            return request;
        }
    }

    internal sealed class AlignmentJob
    {
        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        public readonly Guid Member;
        public readonly AlignmentRequest Request;
        public CancellationToken Token { get { return cancellation.Token; } }

        public AlignmentJob(Guid member, AlignmentRequest request)
        {
            Member = member;
            Request = request;
        }

        public void Cancel() { cancellation.Cancel(); }
    }

    internal enum AlignmentStatus : byte
    {
        Complete = 1, Unavailable, Stale, Busy
    }

    internal sealed class ComparisonFrame
    {
        public const int MaxBytes = 48 * 1024;
        public const int MaxDimension = 640;
        public const int ChunkBytes = 4095;
        public readonly Guid Request;
        public readonly double RoomPosition;
        public readonly double LocalPosition;
        public readonly byte[] Jpeg;

        public ComparisonFrame(Guid request, double roomPosition, double localPosition, byte[] jpeg)
        {
            Request = request;
            RoomPosition = roomPosition;
            LocalPosition = localPosition;
            Jpeg = jpeg;
        }

        public byte[][] Encode()
        {
            var packets = new byte[1 + (Jpeg.Length + ChunkBytes - 1) / ChunkBytes][];
            packets[0] = Wire.Encode(Message.ComparisonHeader, output =>
            {
                output.Write(Request.ToByteArray());
                output.Write(RoomPosition);
                output.Write(LocalPosition);
                output.Write(Jpeg.Length);
            });
            for (int index = 1; index < packets.Length; index++)
            {
                int offset = (index - 1) * ChunkBytes;
                packets[index] = Wire.Encode(Message.ComparisonChunk,
                    output => output.Write(Jpeg, offset, Math.Min(ChunkBytes, Jpeg.Length - offset)));
            }
            return packets;
        }
    }

    // One bounded frame per connection. Playback messages may arrive between its chunks.
    internal sealed class ComparisonReader
    {
        private ComparisonFrame pending;
        private int received;

        public ComparisonFrame Read(Message type, BinaryReader input)
        {
            if (type == Message.ComparisonHeader)
            {
                if (pending != null)
                    throw new InvalidDataException("Comparison frame already pending.");
                var request = Wire.ReadId(input);
                var roomPosition = input.ReadDouble();
                double localPosition = input.ReadDouble();
                int length = input.ReadInt32();
                Wire.RequireEnd(input);
                if (request == Guid.Empty || !PlaybackState.IsValidPosition(roomPosition) ||
                    !PlaybackState.IsValidPosition(localPosition) || length < 4 || length > ComparisonFrame.MaxBytes)
                    throw new InvalidDataException("Invalid comparison header.");
                pending = new ComparisonFrame(request, roomPosition, localPosition, new byte[length]);
                received = 0;
                return null;
            }
            if (pending == null)
                throw new InvalidDataException("Comparison header required.");
            int chunk = Math.Min(ComparisonFrame.ChunkBytes, pending.Jpeg.Length - received);
            if (input.Read(pending.Jpeg, received, chunk) != chunk)
                throw new EndOfStreamException();
            Wire.RequireEnd(input);
            received += chunk;
            if (received != pending.Jpeg.Length)
                return null;
            var frame = pending;
            pending = null;
            return frame;
        }
    }
}
