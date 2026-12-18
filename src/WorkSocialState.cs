using System;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Web.WebView2.Core;

namespace TwinPlay
{
    internal sealed class WorkSocialContext
    {
        public long Order { get; set; }
        public string ExpectedAuthor { get; set; }
        public string Binding { get; set; }
        public Dictionary<string, string> Drafts { get; set; }
    }

    internal sealed class WorkSocialState
    {
        public bool? Liked { get; set; }
        public bool? Favorited { get; set; }
        public bool? Following { get; set; }
        public string AuthorAvatar { get; set; }
        public string AuthorName { get; set; }
        public string PlayingEpisodeId { get; set; }
        public string AuthorId { get; set; }
        public long? Likes { get; set; }
        public long? Comments { get; set; }
        public long? Favorites { get; set; }
        public long? Shares { get; set; }
        public long? Danmaku { get; set; }
        public long? Coins { get; set; }
        public bool Shown { get; set; }
        public int CommentCount { get; set; }
        public string Outcome { get; set; }

        internal static bool TryInput(CoreWebView2WebMessageReceivedEventArgs args, out string input)
        {
            input = null;
            string json = args.WebMessageAsJson;
            if (json.Length > 80000 || !json.StartsWith("\"social", StringComparison.Ordinal) &&
                !json.StartsWith("\"workSocialDraft:", StringComparison.Ordinal))
                return false;
            input = args.TryGetWebMessageAsString();
            return input == "socialLogin" || input == "socialDraftUnavailable" ||
                input.StartsWith("workSocialDraft:", StringComparison.Ordinal);
        }

        internal static readonly Lazy<string> Script = new Lazy<string>(() =>
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("TwinPlay.WorkSocial.js")))
                return reader.ReadToEnd().TrimEnd();
        });
    }
}
