using System;
using System.IO;
using System.Reflection;

namespace TwinPlay
{
    internal sealed class WorkSocialState
    {
        public bool? Liked { get; set; }
        public bool? Favorited { get; set; }
        public bool Shown { get; set; }
        public int CommentCount { get; set; }
        public string Outcome { get; set; }

        internal static readonly Lazy<string> Script = new Lazy<string>(() =>
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("TwinPlay.WorkSocial.js")))
                return reader.ReadToEnd().TrimEnd();
        });
    }
}
