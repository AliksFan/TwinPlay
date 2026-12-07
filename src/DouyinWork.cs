using System;
using System.Web;

namespace TwinPlay
{
    internal sealed class DouyinWork
    {
        public string Id { get; private set; }
        public string Url { get { return "https://www.douyin.com/video/" + Id; } }
        internal string ModalUrl { get { return "https://www.douyin.com/jingxuan?modal_id=" + Id; } }

        private DouyinWork(string id) { Id = id; }

        public static bool TryParse(string value, out DouyinWork work)
        {
            work = null;
            if (string.IsNullOrWhiteSpace(value))
                return false;
            value = value.Trim();
            if (!IsId(value))
            {
                Uri uri;
                if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || !IsOfficial(uri, "www.douyin.com") ||
                    !uri.AbsolutePath.StartsWith("/video/", StringComparison.Ordinal))
                    return false;
                value = uri.AbsolutePath.Substring("/video/".Length).TrimEnd('/');
                if (!IsId(value))
                    return false;
            }
            work = new DouyinWork(value);
            return true;
        }

        private static bool IsId(string value)
        {
            if (value.Length < 15 || value.Length > 22 || value[0] == '0')
                return false;
            foreach (var digit in value)
                if (digit < '0' || digit > '9')
                    return false;
            return true;
        }

        internal static bool IsOfficial(Uri uri, string host)
        {
            return uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
                uri.UserInfo.Length == 0 && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase);
        }

        internal bool Matches(Uri uri, bool modal)
        {
            if (modal)
                return IsOfficial(uri, "www.douyin.com") && uri.AbsolutePath == "/jingxuan" &&
                    HttpUtility.ParseQueryString(uri.Query)["modal_id"] == Id;
            DouyinWork actual;
            return TryParse(uri.AbsoluteUri, out actual) && actual.Id == Id;
        }
    }
}
