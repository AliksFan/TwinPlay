using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace TwinPlay
{
    internal static class BilibiliShareLink
    {
        private static readonly Regex Links = new Regex(
            @"https?://[^\s<>【】「」《》“”‘’""，。；、！？]+",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly Regex ShortPath = new Regex(@"\A/[a-zA-Z0-9_-]{1,80}/?\z", RegexOptions.CultureInvariant);

        internal enum LinkIssue { None, UnsupportedLink, UnsupportedDomain, InvalidPart }

        public static Uri Find(string text)
        {
            Uri link;
            return Inspect(text, out link) == LinkIssue.None ? link : null;
        }

        internal static LinkIssue Inspect(string text, out Uri link)
        {
            link = null;
            bool wrongDomain = false;
            bool invalidPart = false;
            var links = Links.Matches(text ?? "").Cast<Match>()
                .Select(match => Parse(match.Value.TrimEnd(')', ']', '}', '）', '］', '.', ',', ';', '!', '?')))
                .Where(uri => uri != null).Distinct();
            foreach (var uri in links)
            {
                EpisodeSource source;
                bool shortLink = IsShort(uri);
                bool badPart = shortLink ? HasInvalidPart(uri) : IsInvalidVideoPart(uri);
                if (shortLink || badPart || TryEpisode(uri, out source))
                {
                    if (link != null)
                    {
                        link = null;
                        return LinkIssue.UnsupportedLink;
                    }
                    link = uri;
                    invalidPart = badPart;
                }
                else if (!IsOfficialVideoHost(uri) && uri.Host != "b23.tv")
                    wrongDomain = true;
            }
            if (invalidPart)
            {
                link = null;
                return LinkIssue.InvalidPart;
            }
            if (link != null)
                return LinkIssue.None;
            return wrongDomain ? LinkIssue.UnsupportedDomain : LinkIssue.UnsupportedLink;
        }

        private static bool IsInvalidVideoPart(Uri uri)
        {
            if (!IsOfficialVideoHost(uri) || !HasInvalidPart(uri))
                return false;
            EpisodeSource source;
            return TryEpisode(new UriBuilder(uri) { Query = "" }.Uri, out source) && !source.IsBangumi;
        }

        private static bool HasInvalidPart(Uri uri)
        {
            var part = HttpUtility.ParseQueryString(uri.Query)["p"];
            int number;
            return part != null && (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out number) ||
                number < 1 || number > EpisodePlaylist.MaxSlots);
        }

        private static bool IsOfficialVideoHost(Uri uri)
        {
            return uri.Host == "www.bilibili.com" || uri.Host == "bilibili.com" || uri.Host == "m.bilibili.com";
        }

        public static bool TryEpisode(Uri uri, out EpisodeSource source)
        {
            source = null;
            if (!Trusted(uri) || !IsOfficialVideoHost(uri))
                return false;
            var canonical = new UriBuilder(uri) { Host = "www.bilibili.com" };
            return EpisodeSource.TryBilibili(canonical.Uri.AbsoluteUri, out source);
        }

        public static async Task<EpisodeSource> ResolveAsync(Uri uri, CancellationToken cancellation)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                return await FollowAsync(uri, ReadRedirectAsync, timeout.Token);
            }
        }

        internal static async Task<EpisodeSource> FollowAsync(Uri next, Func<Uri, CancellationToken, Task<Uri>> redirect,
            CancellationToken cancellation)
        {
            const int maxRedirects = 5;
            var sharedPart = IsShort(next) ? HttpUtility.ParseQueryString(next.Query)["p"] : null;
            if (sharedPart != null && HasInvalidPart(next))
                return null;
            for (int hop = 0; hop <= maxRedirects; hop++)
            {
                cancellation.ThrowIfCancellationRequested();
                EpisodeSource source;
                if (TryEpisode(next, out source))
                {
                    // b23.tv can strip a part explicitly attached to the short share.
                    if (sharedPart != null && !source.IsBangumi && HttpUtility.ParseQueryString(next.Query)["p"] == null)
                    {
                        var withPart = new UriBuilder(source.Url) { Query = "p=" + sharedPart };
                        TryEpisode(withPart.Uri, out source);
                    }
                    return source;
                }
                if (hop == maxRedirects || !IsShort(next))
                    return null;
                next = await redirect(next, cancellation);
            }
            return null;
        }

        private static Uri Parse(string text)
        {
            Uri uri;
            if (!Uri.TryCreate(text, UriKind.Absolute, out uri) || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                return null;
            if (uri.Scheme == Uri.UriSchemeHttp)
                uri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
            return uri;
        }

        private static bool Trusted(Uri uri)
        {
            return uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
                uri.IsDefaultPort && uri.UserInfo.Length == 0;
        }

        private static bool IsShort(Uri uri)
        {
            return Trusted(uri) && uri.Host == "b23.tv" && ShortPath.IsMatch(uri.AbsolutePath);
        }

        private static async Task<Uri> ReadRedirectAsync(Uri uri, CancellationToken cancellation)
        {
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.AllowAutoRedirect = false;
            request.UserAgent = "TwinPlay (Bilibili share link)";
            using (cancellation.Register(request.Abort))
            using (var response = (HttpWebResponse)await request.GetResponseAsync())
            {
                int status = (int)response.StatusCode;
                var location = response.Headers[HttpResponseHeader.Location];
                Uri next;
                return (status == 301 || status == 302 || status == 303 || status == 307 || status == 308) &&
                    !string.IsNullOrWhiteSpace(location) && Uri.TryCreate(uri, location, out next) ? next : null;
            }
        }
    }
}
