using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace TwinPlay
{
    internal static class BilibiliSeasonCatalog
    {
        private const int MaxResponse = 4 * 1024 * 1024;

        public static Task<BilibiliSample> LoadAsync(EpisodeSource source)
        {
            return Task.Run(() => Load(source));
        }

        private static BilibiliSample Load(EpisodeSource source)
        {
            // This is the public catalog endpoint used by the official page. It needs no account data.
            string parameter = source.EpisodeId > 0 ? "ep_id=" + source.EpisodeId.ToString(CultureInfo.InvariantCulture) :
                "season_id=" + source.SeasonId.ToString(CultureInfo.InvariantCulture);
            var request = (HttpWebRequest)WebRequest.Create("https://api.bilibili.com/pgc/view/web/season?" + parameter);
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 8000;
            try
            {
                SeasonResponse catalog;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > MaxResponse)
                        return null;
                    using (var stream = response.GetResponseStream())
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        var json = new StringBuilder();
                        var buffer = new char[8192];
                        int count;
                        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (json.Length + count > MaxResponse)
                                return null;
                            json.Append(buffer, 0, count);
                        }
                        catalog = new JavaScriptSerializer { MaxJsonLength = MaxResponse }.Deserialize<SeasonResponse>(json.ToString());
                    }
                }
                var season = catalog == null || catalog.code != 0 ? null : catalog.result;
                if (season == null || season.season_id <= 0 || season.episodes == null ||
                    source.SeasonId > 0 && source.SeasonId != season.season_id ||
                    source.EpisodeId > 0 && !season.episodes.Any(episode => episode != null && episode.id == source.EpisodeId))
                    return null;
                var parts = new List<BilibiliPart>();
                foreach (var episode in season.episodes)
                {
                    if (episode == null || episode.section_type != 0 || episode.is_view_hide ||
                        episode.id <= 0 || episode.cid <= 0 || !EpisodeSource.IsBvid(episode.bvid))
                        continue;
                    parts.Add(new BilibiliPart
                    {
                        Part = parts.Count + 1, EpisodeId = episode.id, Cid = episode.cid, Bvid = episode.bvid,
                        Title = Title(episode.long_title, episode.show_title, episode.title, season.title)
                    });
                }
                return new BilibiliSample { SeasonId = season.season_id, ShowTitle = Title(season.title), Parts = parts.ToArray() };
            }
            catch (Exception error)
            {
                if (!(error is WebException || error is IOException || error is ArgumentException ||
                    error is InvalidOperationException || error is FormatException || error is OverflowException ||
                    error.InnerException is FormatException || error.InnerException is OverflowException))
                    throw;
                return null;
            }
        }

        private static string Title(params string[] values)
        {
            string title = values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            return title == null || title.Length <= 200 ? title : title.Substring(0, 200);
        }

        private sealed class SeasonResponse
        {
            public int code { get; set; }
            public Season result { get; set; }
        }

        private sealed class Season
        {
            public long season_id { get; set; }
            public string title { get; set; }
            public SeasonEpisode[] episodes { get; set; }
        }

        private sealed class SeasonEpisode
        {
            public long id { get; set; }
            public long cid { get; set; }
            public int section_type { get; set; }
            public bool is_view_hide { get; set; }
            public string bvid { get; set; }
            public string long_title { get; set; }
            public string show_title { get; set; }
            public string title { get; set; }
        }
    }
}
