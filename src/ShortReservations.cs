using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TwinPlay
{
    internal sealed class ShortReservation
    {
        public readonly Guid Member;
        public readonly Guid Token;
        public readonly ShortWork Work;
        public readonly ShortWork[] Additional;
        public readonly bool CanUse;

        public ShortReservation(Guid member, Guid token, ShortWork work, ShortWork[] additional = null, bool canUse = true)
        {
            Member = member;
            Token = token;
            Work = work;
            Additional = additional ?? new ShortWork[0];
            CanUse = canUse;
        }
    }

    internal sealed class ShortReservations
    {
        public const int RecentLimit = 3;
        public const int ForwardLimit = 5;
        public const int AdditionalLimit = 2;
        public readonly long Selection;
        public readonly ShortReservation[] Entries;
        public readonly ShortWork[] Recent;
        public readonly bool? CanGoBack;
        public readonly Guid[] Controllers;
        public readonly ShortWork[] Backward;
        public readonly ShortWork[] Forward;
        public readonly Guid ChangeActor;
        public readonly Guid ChangeToken;

        public bool HasLookahead { get { return Controllers != null; } }

        public ShortReservations(long selection, ShortReservation[] entries, ShortWork[] recent, bool? canGoBack = null,
            Guid[] controllers = null, ShortWork[] backward = null, ShortWork[] forward = null,
            Guid changeActor = default(Guid), Guid changeToken = default(Guid))
        {
            Selection = selection;
            Entries = entries;
            Recent = recent;
            CanGoBack = canGoBack;
            Controllers = controllers;
            Backward = backward ?? new ShortWork[0];
            Forward = forward ?? new ShortWork[0];
            ChangeActor = changeActor;
            ChangeToken = changeToken;
        }

        public byte[] Encode(bool includeRecent = false, bool includeHistoryPosition = false, bool includeLookahead = false)
        {
            return Wire.Encode(Message.ShortReservations, output =>
            {
                output.Write(Selection);
                // Older peers only receive reservations they can use directly.
                var entries = includeLookahead ? Entries : Entries.Where(entry => entry.CanUse).ToArray();
                output.Write((byte)entries.Length);
                foreach (var entry in entries)
                {
                    output.Write(entry.Member.ToByteArray());
                    output.Write(entry.Token.ToByteArray());
                    entry.Work.Write(output);
                    if (includeLookahead)
                        WriteWorks(output, entry.Additional);
                }
                if (includeRecent)
                {
                    output.Write((byte)Recent.Length);
                    foreach (var work in Recent)
                        work.Write(output);
                }
                if (includeHistoryPosition)
                    output.Write(CanGoBack.GetValueOrDefault());
                if (includeLookahead)
                {
                    output.Write((byte)Controllers.Length);
                    foreach (var controller in Controllers)
                        output.Write(controller.ToByteArray());
                    WriteWorks(output, Backward);
                    WriteWorks(output, Forward);
                    output.Write(ChangeActor.ToByteArray());
                    output.Write(ChangeToken.ToByteArray());
                }
            });
        }

        internal static void WriteWorks(BinaryWriter output, ShortWork[] works)
        {
            output.Write((byte)works.Length);
            foreach (var work in works)
                work.Write(output);
        }

        internal static ShortWork[] ReadWorks(BinaryReader input, int limit)
        {
            int count = input.ReadByte();
            if (count > limit)
                throw new InvalidDataException("Invalid short-video lookahead count.");
            var works = new ShortWork[count];
            for (int i = 0; i < count; i++)
                works[i] = ShortWork.Read(input);
            return works;
        }

        public IEnumerable<ShortWork> PreloadOrder(ShortWork current, Func<ShortReservation, ShortWork, bool> eligible = null)
        {
            if (!HasLookahead)
                return Entries.Where(entry => eligible == null || eligible(entry, entry.Work)).Select(entry => entry.Work)
                    .GroupBy(work => work.Url).Select(group => group.First()).Take(ForwardLimit);

            var used = new HashSet<string>(StringComparer.Ordinal);
            if (current != null)
                used.Add(current.Url);
            int total = Controllers.Length <= 1 ? 3 : Controllers.Length == 2 ? 4 : ForwardLimit;
            var works = Forward.Where(work => used.Add(work.Url)).Take(total).ToList();
            var entries = Entries.ToDictionary(entry => entry.Member);
            used.UnionWith(Recent.Select(work => work.Url));
            used.UnionWith(Backward.Select(work => work.Url));
            for (int index = 0; index < Controllers.Length && works.Count < total; index++)
            {
                ShortReservation entry;
                if (!entries.TryGetValue(Controllers[index], out entry))
                    continue;
                int share = index != 0 ? 1 : Controllers.Length <= 3 ? 3 : Controllers.Length == 4 ? 2 : 1;
                foreach (var work in new[] { entry.Work }.Concat(entry.Additional)
                    .Where(work => (eligible == null || eligible(entry, work)) && used.Add(work.Url)).Take(share))
                {
                    works.Add(work);
                    if (works.Count == total)
                        break;
                }
            }
            return works;
        }

        public static ShortReservations Read(BinaryReader input, bool includeRecent, bool includeHistoryPosition = false,
            bool includeLookahead = false)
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
                var work = ShortWork.Read(input);
                entries[i] = new ShortReservation(member, token, work, includeLookahead ? ReadWorks(input, AdditionalLimit) : null);
            }
            ShortWork[] recent = null;
            if (includeRecent)
            {
                count = input.ReadByte();
                if (count > RecentLimit || count != 0 && selection == 0)
                    throw new InvalidDataException("Invalid recent short-video count.");
                recent = new ShortWork[count];
                for (int i = 0; i < count; i++)
                    recent[i] = ShortWork.Read(input);
            }
            bool? canGoBack = null;
            if (includeHistoryPosition)
            {
                int flag = input.ReadByte();
                if (flag > 1 || flag == 1 && selection == 0)
                    throw new InvalidDataException("Invalid short-video history position.");
                canGoBack = flag == 1;
            }
            Guid[] controllers = null;
            ShortWork[] backward = null, forward = null;
            Guid actor = Guid.Empty, tokenOfChange = Guid.Empty;
            if (includeLookahead)
            {
                count = input.ReadByte();
                if (count > Room.Capacity || count != 0 && selection == 0)
                    throw new InvalidDataException("Invalid short-video controllers.");
                controllers = new Guid[count];
                var unique = new HashSet<Guid>();
                for (int i = 0; i < count; i++)
                {
                    var id = Wire.ReadId(input);
                    if (id == Guid.Empty || !unique.Add(id))
                        throw new InvalidDataException("Invalid short-video controller.");
                    controllers[i] = id;
                }
                backward = ReadWorks(input, selection == 0 ? 0 : 2);
                forward = ReadWorks(input, selection == 0 ? 0 : ForwardLimit);
                actor = Wire.ReadId(input);
                tokenOfChange = Wire.ReadId(input);
                if (selection == 0 && (actor != Guid.Empty || tokenOfChange != Guid.Empty))
                    throw new InvalidDataException("Invalid short-video change.");
            }
            Wire.RequireEnd(input);
            return new ShortReservations(selection, entries, recent, canGoBack, controllers, backward, forward, actor, tokenOfChange);
        }
    }
}
