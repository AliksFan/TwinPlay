using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TwinPlay
{
    internal enum EpisodeKind : byte { Missing, Local, Bilibili, Bangumi }

    internal struct EpisodeReference
    {
        public readonly EpisodeKind Kind;
        public readonly string Bvid;
        public readonly int Part;
        public readonly long EpisodeId;
        public readonly long SeasonId;

        private EpisodeReference(EpisodeKind kind, string bvid, int part, long episodeId, long seasonId = 0)
        {
            Kind = kind;
            Bvid = bvid;
            Part = part;
            EpisodeId = episodeId;
            SeasonId = seasonId;
        }

        public bool IsShareable { get { return Kind == EpisodeKind.Bilibili || Kind == EpisodeKind.Bangumi; } }

        public string Label
        {
            get
            {
                switch (Kind)
                {
                    case EpisodeKind.Local: return "本地";
                    case EpisodeKind.Bilibili: return "B 站投稿 · P" + Part + " · " + Bvid;
                    case EpisodeKind.Bangumi: return "正版番剧 · 第 " + Part + " 集 · ep" + EpisodeId;
                    default: return "缺片";
                }
            }
        }

        public static EpisodeReference FromSource(EpisodeSource source) { return FromSource(source, false); }

        public static EpisodeReference FromCinemaSource(EpisodeSource source) { return FromSource(source, true); }

        private static EpisodeReference FromSource(EpisodeSource source, bool keepLocalPlaceholder)
        {
            if (source == null || !source.IsAvailable && !keepLocalPlaceholder)
                return default(EpisodeReference);
            if (!source.IsWeb)
                return new EpisodeReference(EpisodeKind.Local, null, 0, 0);
            if (source.Part < 1 || source.Part > EpisodePlaylist.MaxSlots)
                return default(EpisodeReference);
            if (source.IsBangumi)
                return source.EpisodeId > 0
                    ? new EpisodeReference(EpisodeKind.Bangumi, null, source.Part, source.EpisodeId, source.SeasonId)
                    : default(EpisodeReference);
            return new EpisodeReference(EpisodeKind.Bilibili, source.Bvid, source.Part, 0);
        }

        public EpisodeSource ToLocalSource()
        {
            if (Kind == EpisodeKind.Bilibili)
                return new EpisodeSource(Bvid, Part, 0, null);
            if (Kind == EpisodeKind.Bangumi)
                return new EpisodeSource(EpisodeId, SeasonId, part: Part);
            return null;
        }

        public void Write(BinaryWriter output)
        {
            output.Write((byte)Kind);
            if (IsShareable)
                output.Write((ushort)Part);
            if (Kind == EpisodeKind.Bilibili)
                output.Write(Bvid);
            else if (Kind == EpisodeKind.Bangumi)
            {
                output.Write(EpisodeId);
                output.Write(SeasonId);
            }
        }

        public static EpisodeReference Read(BinaryReader input)
        {
            var kind = (EpisodeKind)input.ReadByte();
            if (kind == EpisodeKind.Missing || kind == EpisodeKind.Local)
                return new EpisodeReference(kind, null, 0, 0);
            if (kind != EpisodeKind.Bilibili && kind != EpisodeKind.Bangumi)
                throw new InvalidDataException("Invalid episode source kind.");
            int part = input.ReadUInt16();
            if (part < 1 || part > EpisodePlaylist.MaxSlots)
                throw new InvalidDataException("Invalid episode number.");
            if (kind == EpisodeKind.Bilibili)
            {
                var bvid = input.ReadString();
                if (!EpisodeSource.IsBvid(bvid))
                    throw new InvalidDataException("Invalid Bilibili video ID.");
                return new EpisodeReference(kind, bvid, part, 0);
            }
            long episodeId = Wire.ReadSequence(input);
            long seasonId = Wire.ReadSequence(input);
            if (episodeId == 0)
                throw new InvalidDataException("Invalid Bangumi episode ID.");
            return new EpisodeReference(kind, null, part, episodeId, seasonId);
        }
    }

    // The room receives immutable slot metadata. Paths, CIDs, offsets and account data are local.
    internal sealed class EpisodePlaylist
    {
        public const int MaxSlots = 4096;
        private readonly EpisodeReference[] slots;
        public int Length { get { return slots.Length; } }
        public readonly bool CanShare;

        private EpisodePlaylist(EpisodeReference[] slots)
        {
            this.slots = slots;
            CanShare = slots.Any(slot => slot.IsShareable);
        }

        public static EpisodePlaylist FromSources(IEnumerable<EpisodeSource> sources)
        {
            return new EpisodePlaylist(sources.Select(EpisodeReference.FromSource).ToArray());
        }

        public static EpisodePlaylist FromCinemaSources(IEnumerable<EpisodeSource> sources)
        {
            return new EpisodePlaylist(sources.Select(EpisodeReference.FromCinemaSource).ToArray());
        }

        public EpisodeReference At(int slot)
        {
            return slot > 0 && slot <= slots.Length ? slots[slot - 1] : default(EpisodeReference);
        }

        public bool HasVideo(int slot) { return At(slot).Kind != EpisodeKind.Missing; }

        public EpisodeSource[] CopySources()
        {
            return slots.Select(slot => slot.ToLocalSource()).ToArray();
        }

        public EpisodePlaylist PublicOnly()
        {
            return new EpisodePlaylist(slots.Select(slot => slot.IsShareable ? slot : default(EpisodeReference)).ToArray());
        }

        public void Write(BinaryWriter output)
        {
            output.Write((ushort)slots.Length);
            foreach (var slot in slots)
                slot.Write(output);
        }

        public static EpisodePlaylist Read(BinaryReader input, bool copying = false)
        {
            var playlist = ReadSlots(input, publicOnly: copying);
            if (copying && !playlist.CanShare)
                throw new InvalidDataException("A copied playlist must include a public source.");
            return playlist;
        }

        public static EpisodePlaylist ReadPublic(BinaryReader input)
        {
            return ReadSlots(input, publicOnly: true);
        }

        private static EpisodePlaylist ReadSlots(BinaryReader input, bool publicOnly)
        {
            int count = input.ReadUInt16();
            if (count > MaxSlots)
                throw new InvalidDataException("Too many episode slots.");
            var slots = new EpisodeReference[count];
            for (int i = 0; i < count; i++)
            {
                slots[i] = EpisodeReference.Read(input);
                if (publicOnly && slots[i].Kind == EpisodeKind.Local)
                    throw new InvalidDataException("A public playlist cannot include local sources.");
            }
            return new EpisodePlaylist(slots);
        }
    }
}
