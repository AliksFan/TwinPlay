using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace TwinPlay
{
    internal static class EpisodeOrdering
    {
        private const RegexOptions Pattern = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const string Number = @"[0-9]+";
        private const string Boundary = @"(?<![A-Za-z0-9])";
        private const string ExtraToken = @"(?:花絮|番外|特典|预告|" + Boundary + @"(?:SP|OVA|OAD|NCOP|NCED|OP|ED|PV)(?:[\s._-]*[0-9]+)?(?![A-Za-z0-9]))";
        private static readonly Regex SeasonEpisode = new Regex(Boundary + @"S(?<season>" + Number +
            @")[\s._-]*E(?<episode>" + Number + @")(?![A-Za-z0-9])", Pattern);
        private static readonly Regex ChineseEpisode = new Regex(@"第\s*(?<episode>" + Number + @")\s*集", Pattern);
        private static readonly Regex BracketEpisode = new Regex(@"\[(?<episode>" + Number + @")\]", Pattern);
        private static readonly Regex SeasonSuffix = new Regex(@"(?:第\s*(?<season>" + Number + @")\s*季|" +
            Boundary + @"S(?<season>" + Number + @"))[\s._-]*$", Pattern);
        private static readonly Regex Extra = new Regex(ExtraToken, Pattern);
        private static readonly Regex Separators = new Regex(@"[\s._\-]+", RegexOptions.CultureInvariant);
        private static readonly char[] WorkEdges = { ' ', '-', '_', '.', '[', ']', '(', ')', '【', '】', '（', '）' };

        private sealed class Group
        {
            internal readonly Dictionary<int, EpisodeSource> Episodes = new Dictionary<int, EpisodeSource>();
            internal readonly List<EpisodeSource> Extras = new List<EpisodeSource>();
            internal int Last;
        }

        internal static bool TryOrder(IList<EpisodeSource> sources, out List<EpisodeSource> ordered)
        {
            var byKey = new Dictionary<string, Group>(StringComparer.Ordinal);
            var groups = new List<Group>();
            var ungrouped = new List<EpisodeSource>();
            foreach (var source in sources)
            {
                if (source == null)
                    continue;
                string key;
                int number;
                if (!TryGroup(source, out key, out number))
                {
                    ungrouped.Add(source);
                    continue;
                }
                Group group;
                if (!byKey.TryGetValue(key, out group))
                {
                    group = new Group();
                    byKey.Add(key, group);
                    groups.Add(group);
                }
                if (number == 0 || group.Episodes.ContainsKey(number))
                {
                    group.Extras.Add(source);
                    continue;
                }
                group.Episodes.Add(number, source);
                group.Last = Math.Max(group.Last, number);
            }

            int needed = ungrouped.Count + groups.Sum(group => group.Last + group.Extras.Count);
            ordered = null;
            if (needed > EpisodePlaylist.MaxSlots)
                return false;
            ordered = new List<EpisodeSource>(Math.Max(needed, sources.Count));
            foreach (var group in groups)
            {
                for (int number = 1; number <= group.Last; number++)
                {
                    EpisodeSource source;
                    group.Episodes.TryGetValue(number, out source);
                    ordered.Add(source);
                }
                ordered.AddRange(group.Extras);
            }
            ordered.AddRange(ungrouped);
            while (ordered.Count < sources.Count)
                ordered.Add(null);
            return true;
        }

        internal static int LocalEpisodeNumber(EpisodeSource source)
        {
            string key;
            int number;
            return source != null && source.FilePath != null && TryGroup(source, out key, out number) &&
                number <= EpisodePlaylist.MaxSlots ? number : 0;
        }

        private static bool TryGroup(EpisodeSource source, out string key, out int number)
        {
            key = null;
            number = source.Part;
            if (source.IsBangumi)
            {
                key = "season:" + source.SeasonId.ToString(CultureInfo.InvariantCulture);
                return source.SeasonId > 0 && source.EpisodeId > 0 && number > 0;
            }
            if (source.IsWeb)
            {
                key = "video:" + source.Bvid;
                return number > 0;
            }

            if (source.IsLocalPlaceholder)
                return false;
            var name = Path.GetFileNameWithoutExtension(source.FilePath);
            if (string.IsNullOrWhiteSpace(name))
                return false;
            var episode = SeasonEpisode.Match(name);
            if (!episode.Success)
                episode = ChineseEpisode.Match(name);
            bool bracket = !episode.Success;
            if (bracket)
            {
                episode = BracketEpisode.Matches(name).Cast<Match>().FirstOrDefault(match =>
                {
                    int value = Ordinal(match.Groups["episode"].Value);
                    return value > 0 && (value < 1900 || value > 2099);
                }) ?? Match.Empty;
            }

            var extra = Extra.Match(name, episode.Success ? episode.Index + episode.Length : 0);
            if (!episode.Success && !extra.Success)
                return false;
            bool isExtra = extra.Success;
            int prefixEnd = episode.Success ? episode.Index : extra.Index;
            var work = name.Substring(0, prefixEnd);
            var season = episode.Groups["season"];
            var suffix = SeasonSuffix.Match(work);
            if (suffix.Success)
            {
                if (!season.Success)
                    season = suffix.Groups["season"];
                work = work.Substring(0, suffix.Index);
            }
            work = Separators.Replace(work.Trim(WorkEdges), " ").ToUpperInvariant();
            if (work.Length == 0)
            {
                if (bracket)
                    return false;
                work = "folder:" + Path.GetDirectoryName(source.FilePath).ToUpperInvariant();
            }
            int seasonNumber = season.Success ? Ordinal(season.Value) : 1;
            number = isExtra ? 0 : Ordinal(episode.Groups["episode"].Value);
            key = "local:" + seasonNumber.ToString(CultureInfo.InvariantCulture) + ":" + work;
            return seasonNumber > 0 && (number > 0 || isExtra);
        }

        private static int Ordinal(string value)
        {
            int number;
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number)
                ? Math.Min(number, EpisodePlaylist.MaxSlots + 1)
                : EpisodePlaylist.MaxSlots + 1;
        }
    }
}
