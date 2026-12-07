using System;
using System.Collections.Generic;
using System.IO;

namespace TwinPlay
{
    internal sealed class ShortReservation
    {
        public readonly Guid Member;
        public readonly Guid Token;
        public readonly ShortWork Work;

        public ShortReservation(Guid member, Guid token, ShortWork work)
        {
            Member = member;
            Token = token;
            Work = work;
        }
    }

    internal sealed class ShortReservations
    {
        public readonly long Selection;
        public readonly ShortReservation[] Entries;

        public ShortReservations(long selection, ShortReservation[] entries)
        {
            Selection = selection;
            Entries = entries;
        }

        public byte[] Encode()
        {
            return Wire.Encode(Message.ShortReservations, output =>
            {
                output.Write(Selection);
                output.Write((byte)Entries.Length);
                foreach (var entry in Entries)
                {
                    output.Write(entry.Member.ToByteArray());
                    output.Write(entry.Token.ToByteArray());
                    entry.Work.Write(output);
                }
            });
        }

        public static ShortReservations Read(BinaryReader input)
        {
            long selection = Wire.ReadSequence(input);
            int count = input.ReadByte();
            if (count > Room.Capacity || count != 0 && selection == 0)
                throw new InvalidDataException("Invalid short reservation count.");
            var entries = new ShortReservation[count];
            var members = new HashSet<Guid>();
            for (int i = 0; i < count; i++)
            {
                var member = Wire.ReadId(input);
                var token = Wire.ReadId(input);
                if (member == Guid.Empty || token == Guid.Empty || !members.Add(member))
                    throw new InvalidDataException("Invalid short reservation identity.");
                entries[i] = new ShortReservation(member, token, ShortWork.Read(input));
            }
            Wire.RequireEnd(input);
            return new ShortReservations(selection, entries);
        }
    }
}
