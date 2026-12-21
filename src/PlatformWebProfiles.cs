using System;
using System.IO;
using Microsoft.Web.WebView2.Core;

namespace TwinPlay
{
    internal static class PlatformWebProfiles
    {
        internal static string BrowserExecutableFolder
        {
            get
            {
                var source = WebViewRuntime.Current.State.Source;
                if (source == WebViewRuntimeSource.None)
                    throw new WebView2RuntimeNotFoundException("没有可用的 WebView2 运行库。");
                return source == WebViewRuntimeSource.Legacy ? LegacyBrowserExecutableFolder : null;
            }
        }

        internal static string LegacyBrowserExecutableFolder
        {
            get
            {
                var application = Path.GetDirectoryName(typeof(PlatformWebProfiles).Assembly.Location);
                return Path.Combine(application, "WebView2Runtime");
            }
        }

        internal static string SharedDirectory
        {
            get
            {
                var path = Environment.GetEnvironmentVariable("TWINPLAY_WEBVIEW_DATA");
                return string.IsNullOrWhiteSpace(path) ?
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinPlay", "WebView2") :
                    Path.GetFullPath(path);
            }
        }

        internal static string DouyinOverride { get { return Environment.GetEnvironmentVariable("TWINPLAY_DOUYIN_WEBVIEW_DATA"); } }

        private static string SelectionFile(bool bilibili)
        {
            string path = bilibili || string.IsNullOrWhiteSpace(DouyinOverride) ? SharedDirectory : Path.GetFullPath(DouyinOverride);
            return Path.Combine(path, bilibili ? "twinplay-bilibili-profile.txt" : "twinplay-douyin-profile.txt");
        }

        private static string Prefix(bool bilibili) { return bilibili ? "TwinPlayBili-" : "TwinPlayDouyin-"; }

        public static string Current(bool bilibili)
        {
            string file = SelectionFile(bilibili);
            string profile;
            try { profile = File.ReadAllText(file).Trim(); }
            catch (FileNotFoundException) { return ""; }
            catch (DirectoryNotFoundException) { return ""; }
            Guid id;
            var prefix = Prefix(bilibili);
            if (profile.StartsWith(prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(profile.Substring(prefix.Length), "N", out id))
                return profile;
            throw new IOException("Invalid TwinPlay web profile selection.");
        }

        public static string NewProfile(bool bilibili) { return Prefix(bilibili) + Guid.NewGuid().ToString("N"); }

        public static void Select(bool bilibili, string profile)
        {
            var file = SelectionFile(bilibili);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, profile);
                if (File.Exists(file))
                    File.Replace(temporary, file, null);
                else
                    File.Move(temporary, file);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        public static CoreWebView2ControllerOptions Options(CoreWebView2Environment environment, string profile)
        {
            if (string.IsNullOrEmpty(profile))
                return null; // Migrate each platform on its first confirmed login or local sign-out.
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = profile;
            return options;
        }

        public static void Delete(CoreWebView2Profile profile)
        {
            try { if (profile != null) profile.Delete(); }
            catch (Exception error)
            {
                RoomLog.Write("PLATFORM_PROFILE_CLEANUP " + error.GetType().Name);
            }
        }
    }
}
