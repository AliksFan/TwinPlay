using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Web;

namespace TwinPlay
{
    internal sealed class EpisodeSource
    {
        private const string BvidPattern = "BV[A-Za-z0-9]{10}";
        private static readonly Regex VideoPath = new Regex(@"\A/video/(" + BvidPattern + @")/?\z",
            RegexOptions.CultureInvariant);
        private static readonly Regex BvidText = new Regex(@"\A" + BvidPattern + @"\z", RegexOptions.CultureInvariant);
        private static readonly Regex BangumiPath = new Regex(@"\A/bangumi/play/(ep|ss)([1-9][0-9]{0,18})/?\z",
            RegexOptions.CultureInvariant);
        public readonly string FilePath;
        public string Bvid { get; private set; }
        public int Part { get; private set; }
        public long Cid { get; private set; }
        public string Title { get; private set; }
        public string ShowTitle { get; private set; }
        public readonly long EpisodeId;
        public long SeasonId { get; private set; }
        public double Offset { get; set; }

        public bool IsBangumi { get { return EpisodeId > 0 || SeasonId > 0; } }
        public bool IsWeb { get { return Bvid != null || IsBangumi; } }
        public string PartLabel { get { return IsBangumi ? Part > 0 ? "第 " + Part + " 集" : "番剧" : "P" + Part; } }
        public string WebIdentity
        {
            get
            {
                if (EpisodeId > 0)
                    return "ep" + EpisodeId.ToString(CultureInfo.InvariantCulture);
                if (SeasonId > 0)
                    return "ss" + SeasonId.ToString(CultureInfo.InvariantCulture);
                return Bvid;
            }
        }

        public bool IsLocalPlaceholder { get { return !IsWeb && FilePath == null; } }
        public bool IsAvailable { get { return IsWeb || File.Exists(FilePath); } }
        public string Label
        {
            get
            {
                if (!IsWeb)
                    return IsLocalPlaceholder ? "本地视频（待补片）" : Path.GetFileName(FilePath);
                return (IsBangumi ? "B 站番剧 · " : "B 站 · ") + PartLabel + " · " + (Title ?? ShowTitle ?? WebIdentity);
            }
        }

        public string Url
        {
            get
            {
                const string site = "https://www.bilibili.com";
                return IsBangumi ? site + "/bangumi/play/" + WebIdentity :
                    site + "/video/" + Bvid + "/?p=" + Part.ToString(CultureInfo.InvariantCulture);
            }
        }

        public EpisodeSource(string filePath) { FilePath = filePath; }

        public EpisodeSource(string bvid, int part, long cid, string title, string showTitle = null)
        {
            Bvid = bvid;
            Part = part;
            Cid = cid;
            Title = title;
            ShowTitle = string.IsNullOrWhiteSpace(showTitle) ? null : showTitle;
        }

        public EpisodeSource(long episodeId, long seasonId, string bvid = null, int part = 0, long cid = 0,
            string title = null, string showTitle = null)
            : this(bvid, part, cid, title, showTitle)
        {
            EpisodeId = episodeId;
            SeasonId = seasonId;
        }

        public EpisodeSource CopyWithOffset()
        {
            var copy = IsWeb ? new EpisodeSource(EpisodeId, SeasonId, Bvid, Part, Cid, Title, ShowTitle) :
                new EpisodeSource(FilePath);
            copy.Offset = Offset;
            return copy;
        }

        public bool ResolvePlayback(BilibiliSample sample)
        {
            if (Cid != 0 || !sample.Ready || sample.Cid <= 0 || sample.Mismatch || sample.MissingPart ||
                (IsBangumi && sample.EpisodeId != EpisodeId))
                return false;
            Cid = sample.Cid;
            var entry = sample.Parts == null ? null : Array.Find(sample.Parts, part => part.Cid == sample.Cid &&
                (IsBangumi ? part.EpisodeId == EpisodeId : part.Part == Part));
            if (entry != null)
            {
                if (IsBangumi)
                {
                    Bvid = entry.Bvid;
                    Part = entry.Part;
                    SeasonId = sample.SeasonId;
                }
                Title = entry.Title;
                ShowTitle = string.IsNullOrWhiteSpace(sample.ShowTitle) ? null : sample.ShowTitle;
            }
            return true;
        }

        public void ReadCatalogName(BilibiliSample catalog)
        {
            if (!IsWeb || catalog == null || catalog.Parts == null ||
                IsBangumi && SeasonId != 0 && SeasonId != catalog.SeasonId)
                return;
            var entry = Array.Find(catalog.Parts, part => IsBangumi ? part.EpisodeId == EpisodeId :
                part.EpisodeId == 0 && part.Bvid == Bvid && part.Part == Part);
            if (entry == null || Cid != 0 && entry.Cid != Cid)
                return;
            if (string.IsNullOrWhiteSpace(Title))
                Title = entry.Title;
            if (string.IsNullOrWhiteSpace(ShowTitle))
                ShowTitle = catalog.ShowTitle;
        }

        public static bool IsBvid(string bvid)
        {
            return bvid != null && BvidText.IsMatch(bvid);
        }

        public bool MatchesUrl(string input)
        {
            EpisodeSource parsed;
            if (!TryBilibili(input, out parsed) || IsBangumi != parsed.IsBangumi)
                return false;
            if (IsBangumi)
                return EpisodeId > 0 ? parsed.EpisodeId == EpisodeId : parsed.SeasonId == SeasonId;
            return Bvid == parsed.Bvid && Part == parsed.Part;
        }

        public static bool TryBilibili(string input, out EpisodeSource source)
        {
            source = null;
            Uri uri;
            if (!Uri.TryCreate((input ?? "").Trim(), UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                (uri.Host != "www.bilibili.com" && uri.Host != "bilibili.com"))
                return false;
            var match = BangumiPath.Match(uri.AbsolutePath);
            long id;
            if (match.Success && long.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out id))
            {
                source = match.Groups[1].Value == "ep" ? new EpisodeSource(id, 0) : new EpisodeSource(0, id);
                return true;
            }
            match = VideoPath.Match(uri.AbsolutePath);
            if (!match.Success)
                return false;
            var partText = HttpUtility.ParseQueryString(uri.Query)["p"];
            int part = 1;
            if (partText != null && (!int.TryParse(partText, NumberStyles.None, CultureInfo.InvariantCulture, out part) ||
                part < 1 || part > EpisodePlaylist.MaxSlots))
                return false;
            source = new EpisodeSource(match.Groups[1].Value, part, 0, null);
            return true;
        }
    }
}
