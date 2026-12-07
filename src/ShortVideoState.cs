using System;
using System.IO;

namespace TwinPlay
{
    internal enum ShortPlatform : byte { Bilibili = 1, Bangumi, Douyin }
    internal enum ShortEndStatus : byte { Idle, AwaitingWork, LeaderUnavailable, FeedUnavailable }
    internal enum ShortResult : byte { Applied, Stale, Forbidden, Unavailable }

    // The room carries only validated public IDs. Platform channels and playback credentials stay local.
    internal sealed class ShortWork
    {
        public readonly ShortPlatform Platform;
        public readonly string Bvid;
        public readonly int Part;
        public readonly long EpisodeId;
        public readonly string DouyinId;

        private ShortWork(ShortPlatform platform, string bvid, int part, long episodeId, string douyinId)
        {
            Platform = platform;
            Bvid = bvid;
            Part = part;
            EpisodeId = episodeId;
            DouyinId = douyinId;
        }

        public static ShortWork Bilibili(string bvid, int part)
        {
            if (!EpisodeSource.IsBvid(bvid))
                throw new ArgumentException("Invalid Bilibili video ID.", "bvid");
            CheckPart(part);
            return new ShortWork(ShortPlatform.Bilibili, bvid, part, 0, null);
        }

        public static ShortWork Bangumi(long episodeId, int part = 1)
        {
            if (episodeId <= 0)
                throw new ArgumentOutOfRangeException("episodeId");
            CheckPart(part);
            return new ShortWork(ShortPlatform.Bangumi, null, part, episodeId, null);
        }

        public static ShortWork Douyin(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 24 || id[0] == '0')
                throw new ArgumentException("Invalid Douyin work ID.", "id");
            foreach (char digit in id)
                if (digit < '0' || digit > '9')
                    throw new ArgumentException("Invalid Douyin work ID.", "id");
            return new ShortWork(ShortPlatform.Douyin, null, 0, 0, id);
        }

        private static void CheckPart(int part)
        {
            if (part < 1 || part > EpisodePlaylist.MaxSlots)
                throw new ArgumentOutOfRangeException("part");
        }

        public EpisodeSource ToBilibiliSource()
        {
            if (Platform == ShortPlatform.Bilibili)
                return new EpisodeSource(Bvid, Part, 0, null);
            if (Platform == ShortPlatform.Bangumi)
                return new EpisodeSource(EpisodeId, 0, part: Part);
            return null;
        }

        public string Url
        {
            get
            {
                return Platform == ShortPlatform.Douyin ? "https://www.douyin.com/video/" + DouyinId : ToBilibiliSource().Url;
            }
        }

        public void Write(BinaryWriter output)
        {
            output.Write((byte)Platform);
            switch (Platform)
            {
                case ShortPlatform.Bilibili:
                    output.Write(Bvid);
                    output.Write((ushort)Part);
                    break;
                case ShortPlatform.Bangumi:
                    output.Write(EpisodeId);
                    output.Write((ushort)Part);
                    break;
                case ShortPlatform.Douyin:
                    output.Write(DouyinId);
                    break;
            }
        }

        public static ShortWork Read(BinaryReader input)
        {
            try
            {
                switch ((ShortPlatform)input.ReadByte())
                {
                    case ShortPlatform.Bilibili:
                        return Bilibili(input.ReadString(), input.ReadUInt16());
                    case ShortPlatform.Bangumi:
                        return Bangumi(input.ReadInt64(), input.ReadUInt16());
                    case ShortPlatform.Douyin:
                        return Douyin(input.ReadString());
                    default:
                        throw new InvalidDataException("Invalid short-video platform.");
                }
            }
            catch (ArgumentException error) { throw new InvalidDataException("Invalid short-video work.", error); }
        }
    }

    internal sealed class ShortVideoState
    {
        public readonly ShortWork Work;
        public readonly long Selection;
        public readonly Guid LastManualLeaderId;
        public readonly ShortEndBehavior EndBehavior;
        public readonly ShortEndStatus EndStatus;
        public readonly Guid AutomaticRequestId;

        public ShortVideoState(ShortEndBehavior behavior, long selection = 0, ShortWork work = null,
            Guid leader = default(Guid), ShortEndStatus status = ShortEndStatus.Idle, Guid request = default(Guid))
        {
            EndBehavior = behavior;
            Selection = selection;
            Work = work;
            LastManualLeaderId = leader;
            EndStatus = status;
            AutomaticRequestId = request;
        }

        public ShortVideoState WithEnd(ShortEndBehavior behavior, ShortEndStatus status, Guid request = default(Guid))
        {
            return new ShortVideoState(behavior, Selection, Work, LastManualLeaderId, status, request);
        }

        public void Write(BinaryWriter output)
        {
            output.Write((byte)EndBehavior);
            output.Write(Selection);
            output.Write(Work != null);
            if (Work != null)
            {
                Work.Write(output);
                output.Write(LastManualLeaderId.ToByteArray());
            }
            output.Write((byte)EndStatus);
            if (EndStatus == ShortEndStatus.AwaitingWork)
                output.Write(AutomaticRequestId.ToByteArray());
        }

        public static ShortVideoState Read(BinaryReader input, RoomMode mode, PlaybackState playback)
        {
            var behavior = (ShortEndBehavior)input.ReadByte();
            long selection = Wire.ReadSequence(input);
            bool hasWork = input.ReadBoolean();
            var work = hasWork ? ShortWork.Read(input) : null;
            var leader = hasWork ? Wire.ReadId(input) : Guid.Empty;
            var status = (ShortEndStatus)input.ReadByte();
            var request = status == ShortEndStatus.AwaitingWork ? Wire.ReadId(input) : Guid.Empty;
            if (behavior < ShortEndBehavior.Loop || behavior > ShortEndBehavior.AutoAdvance ||
                status < ShortEndStatus.Idle || status > ShortEndStatus.FeedUnavailable ||
                (mode == RoomMode.ShortVideo) != (selection != 0) || selection > playback.EpisodeRun ||
                (mode == RoomMode.ShortVideo && (playback.Slot != 1 || playback.LastSlot != 1 ||
                    (!hasWork && playback.Playing))) ||
                (hasWork && (selection == 0 || leader == Guid.Empty)) ||
                (status != ShortEndStatus.Idle && (!hasWork || playback.Playing || behavior != ShortEndBehavior.AutoAdvance)) ||
                (status == ShortEndStatus.AwaitingWork && request == Guid.Empty))
                throw new InvalidDataException("Invalid short-video state.");
            return new ShortVideoState(behavior, selection, work, leader, status, request);
        }
    }
}
