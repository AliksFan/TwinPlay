using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace TwinPlay
{
    internal sealed class RoomChatEntry
    {
        public const int MaxLength = 300;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        // Protocol 10 peers echo any finite clock request. Real samples are positive.
        public const double CapabilityProbe = -48170321;
        public const double CapabilityReply = -48170322;

        public readonly int Sequence;
        public readonly DateTimeOffset Time;
        public readonly Guid Sender;
        public readonly Guid Token;
        public readonly string Name;
        public readonly string Text;
        public readonly double ReceivedAt = PlaybackState.Now;

        public RoomChatEntry(int sequence, DateTimeOffset time, Guid sender, Guid token, string name, string text)
        {
            Sequence = sequence;
            Time = time;
            Sender = sender;
            Token = token;
            Name = name;
            Text = text;
        }

        public static string Normalize(string input)
        {
            var text = input.Trim();
            if (text.Length == 0 || text.Length > MaxLength)
                throw new ArgumentException("请输入 1 至 300 个字符。");
            foreach (char character in text)
                if (char.IsControl(character) || character == '\u2028' || character == '\u2029')
                    throw new ArgumentException("消息需要保持单行。");
            StrictUtf8.GetByteCount(text);
            return text;
        }

        public byte[] Encode()
        {
            return Wire.Encode(Message.ChatEntry, output =>
            {
                output.Write(Sequence);
                output.Write(Time.UtcDateTime.Ticks);
                output.Write(Sender.ToByteArray());
                output.Write(Token.ToByteArray());
                output.Write(Name);
                output.Write(Text);
            });
        }

        public static RoomChatEntry Read(BinaryReader input)
        {
            var sequence = input.ReadInt32();
            var ticks = input.ReadInt64();
            var sender = Wire.ReadId(input);
            var token = Wire.ReadId(input);
            var name = Member.ValidateName(input.ReadString());
            var text = Normalize(input.ReadString());
            Wire.RequireEnd(input);
            if (sequence < 1 || sender == Guid.Empty || token == Guid.Empty || ticks < 0 || ticks > DateTime.MaxValue.Ticks)
                throw new InvalidDataException("Invalid chat entry.");
            return new RoomChatEntry(sequence, new DateTimeOffset(ticks, TimeSpan.Zero), sender, token, name, text);
        }

        public static void Export(string path, IEnumerable<RoomChatEntry> entries)
        {
            using (var output = new StreamWriter(path, false, new UTF8Encoding(true, true)))
                foreach (var entry in entries)
                    output.WriteLine("[{0}] {1}：{2}",
                        entry.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture),
                        entry.Name, entry.Text);
        }
    }

    // One room-wide backlog. Writers read their own cursor one packet at a time.
    internal sealed class RoomChatHistory
    {
        private readonly List<byte[]> packets = new List<byte[]>();

        public int Count { get { lock (packets) return packets.Count; } }

        public void Append(byte[] packet)
        {
            lock (packets)
                packets.Add(packet);
        }

        public byte[] At(int index)
        {
            lock (packets)
                return index < packets.Count ? packets[index] : null;
        }
    }
}
