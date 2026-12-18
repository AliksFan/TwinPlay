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
            return Task.Run(() => source.IsBangumi ? LoadSeason(source) : LoadSubmission(source));
        }

        private static BilibiliSample LoadSeason(EpisodeSource source)
        {
            string parameter = source.EpisodeId > 0 ? "ep_id=" + source.EpisodeId.ToString(CultureInfo.InvariantCulture) :
                "season_id=" + source.SeasonId.ToString(CultureInfo.InvariantCulture);
            var catalog = ReadCatalog<SeasonResponse>("pgc/view/web/season?" + parameter);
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

        private static BilibiliSample LoadSubmission(EpisodeSource source)
        {
            var catalog = ReadCatalog<SubmissionResponse>("x/web-interface/view?bvid=" + source.Bvid);
            var submission = catalog == null || catalog.code != 0 ? null : catalog.data;
            if (submission == null || submission.bvid != source.Bvid || submission.pages == null)
                return null;
            var parts = submission.pages.Where(page => page != null && page.page > 0 && page.cid > 0)
                .Select(page => new BilibiliPart
                {
                    Bvid = submission.bvid, Part = page.page, Cid = page.cid, Title = Title(page.part, submission.title)
                }).ToArray();
            return new BilibiliSample { ShowTitle = Title(submission.title), Parts = parts };
        }

        private static T ReadCatalog<T>(string endpoint) where T : class
        {
            var request = (HttpWebRequest)WebRequest.Create("https://api.bilibili.com/" + endpoint);
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 8000;
            try
            {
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
                        return new JavaScriptSerializer { MaxJsonLength = MaxResponse }.Deserialize<T>(json.ToString());
                    }
                }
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

        private sealed class SubmissionResponse
        {
            public int code { get; set; }
            public Submission data { get; set; }
        }

        private sealed class Submission
        {
            public string bvid { get; set; }
            public string title { get; set; }
            public SubmissionPage[] pages { get; set; }
        }

        private sealed class SubmissionPage
        {
            public int page { get; set; }
            public long cid { get; set; }
            public string part { get; set; }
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
