using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal enum BilibiliInteractionAction { Comments, Coin, Follow }

    internal sealed class BilibiliInteractions
    {
        private static readonly Lazy<string> Script = new Lazy<string>(() =>
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("TwinPlay.BilibiliInteractions.js")))
                return reader.ReadToEnd().TrimEnd();
        });

        public string ShareUrl { get; private set; }
        public bool Comments { get; set; }
        public bool Danmaku { get; set; }
        public bool Like { get; set; }
        public bool Favorite { get; set; }
        public bool Coin { get; set; }
        public bool Follow { get; set; }

        internal static async Task<BilibiliInteractions> ReadAsync(CoreWebView2 browser, EpisodeSource source)
        {
            var json = new JavaScriptSerializer();
            var command = IdentityCommand(json, source);
            var response = await browser.ExecuteScriptAsync("(() => { const identity = window.__twinPlayInteractionIdentity?.(" +
                command + "); if (!identity) return null; const controls = " + Script.Value +
                "(" + PageCommand(json, source) + ",null); return controls ? { controls, episodeId: identity.episodeId } : null; })()");
            var read = json.Deserialize<InteractionRead>(response);
            if (read == null || read.Controls == null)
                return null;
            if (!source.IsBangumi)
                read.Controls.ShareUrl = source.Url;
            else
            {
                long ep;
                if (!long.TryParse(read.EpisodeId, NumberStyles.None, CultureInfo.InvariantCulture, out ep) || ep <= 0)
                    return null;
                read.Controls.ShareUrl = new EpisodeSource(ep, 0).Url;
            }
            return read.Controls;
        }

        internal static Task<string> LocateAsync(CoreWebView2 browser, EpisodeSource source, BilibiliInteractionAction action)
        {
            var json = new JavaScriptSerializer();
            return browser.ExecuteScriptAsync(Script.Value + "(" + PageCommand(json, source) + "," +
                json.Serialize(action.ToString()) + ")");
        }

        internal static async Task<WorkSocialState> SocialAsync(CoreWebView2 browser, EpisodeSource source,
            string action, double right, double width, string workKey, WorkSocialContext context)
        {
            var json = new JavaScriptSerializer();
            var command = json.Serialize(new { action, right, width, workKey, context });
            var response = await browser.ExecuteScriptAsync(WorkSocialState.Script.Value +
                "(" + command + ",panel => (" + Script.Value + ")(" + PageCommand(json, source) +
                ",null," + command + ",panel,() => window.__twinPlayInteractionIdentity?.(" +
                IdentityCommand(json, source) + ")))");
            return json.Deserialize<WorkSocialState>(response);
        }

        private static string IdentityCommand(JavaScriptSerializer json, EpisodeSource source)
        {
            return json.Serialize(new
            {
                bvid = source.Bvid, part = source.Part, cid = Id(source.Cid), episodeId = Id(source.EpisodeId),
                seasonId = Id(source.SeasonId)
            });
        }

        private static string PageCommand(JavaScriptSerializer json, EpisodeSource source)
        {
            return json.Serialize(new
            {
                path = new Uri(source.Url).AbsolutePath.TrimEnd('/'), part = source.IsBangumi ? 0 : source.Part
            });
        }

        private static string Id(long value)
        {
            return value > 0 ? value.ToString(CultureInfo.InvariantCulture) : null;
        }

        private sealed class InteractionRead
        {
            public BilibiliInteractions Controls { get; set; }
            public string EpisodeId { get; set; }
        }
    }

    internal static class BilibiliInteractionWindow
    {
        public static Window Show(Window owner, EpisodeSource source, BilibiliInteractionAction action, Action<int> shortcut)
        {
            EpisodeSource work;
            if (source == null || !source.IsWeb || !EpisodeSource.TryBilibili(source.Url, out work) ||
                (work.IsBangumi && work.EpisodeId == 0))
                return null;

            var view = new WebView2();
            WebViewerInput.EnableIme(view);
            AutomationProperties.SetName(view, "B 站官方作品页");
            var status = new TextBlock { Text = "正在打开 B 站官方作品页…", Margin = new Thickness(12, 8, 12, 8) };
            var panel = new DockPanel();
            DockPanel.SetDock(status, Dock.Top);
            panel.Children.Add(status);
            panel.Children.Add(view);
            var window = new Window
            {
                Owner = owner, Width = 1110, Height = 780, Content = panel,
                Title = "B 站官方作品页", WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            bool closed = false;
            window.Closed += delegate { closed = true; view.Dispose(); };
            window.Loaded += async delegate
            {
                try
                {
                    var environment = await BilibiliBrowser.GetEnvironmentAsync();
                    if (closed) return;
                    try { await view.EnsureCoreWebView2Async(environment,
                        PlatformWebProfiles.Options(environment, PlatformWebProfiles.Current(true))); }
                    catch { BilibiliBrowser.DiscardEnvironment(environment); throw; }
                    if (closed) return;
                    var core = view.CoreWebView2;
                    core.IsMuted = true;
                    core.Settings.AreDevToolsEnabled = false;
                    core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                    core.Settings.AreDefaultContextMenusEnabled = false;
                    core.Settings.IsWebMessageEnabled = true;
                    core.WebMessageReceived += (sender, args) =>
                    {
                        int key;
                        if (!closed && work.MatchesUrl(args.Source) && WebViewerInput.TryShortcut(args.WebMessageAsJson, out key))
                            shortcut(key);
                    };
                    ulong navigation = 0;
                    core.NavigationStarting += (sender, args) =>
                    {
                        args.Cancel = !work.MatchesUrl(args.Uri);
                        if (!args.Cancel) navigation = args.NavigationId;
                    };
                    core.NewWindowRequested += (sender, args) => args.Handled = true;
                    core.DownloadStarting += (sender, args) => args.Cancel = true;
                    core.PermissionRequested += (sender, args) => args.State = CoreWebView2PermissionState.Deny;
                    await WebViewerInput.InstallAsync(core, playerKeys: true);
                    if (closed) return;
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(
                        "if (top === window && location.origin === 'https://www.bilibili.com') " +
                        "addEventListener('play', event => { if (event.target instanceof HTMLMediaElement) event.target.pause(); }, true);");
                    if (closed) return;
                    var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    core.DOMContentLoaded += (sender, args) =>
                    {
                        if (args.NavigationId == navigation) loaded.TrySetResult(work.MatchesUrl(core.Source));
                    };
                    core.NavigationCompleted += (sender, args) =>
                    {
                        if (args.NavigationId == navigation)
                            loaded.TrySetResult(args.IsSuccess && args.HttpStatusCode < 400 && work.MatchesUrl(core.Source));
                    };
                    core.Navigate(work.Url);
                    var completed = await Task.WhenAny(loaded.Task, Task.Delay(18000));
                    if (closed) return;
                    if (completed != loaded.Task || !await loaded.Task)
                    {
                        status.Text = "B 站官方作品页暂时无法打开。";
                        return;
                    }
                    for (int attempt = 0; attempt < 12 && !closed; attempt++)
                    {
                        var found = await BilibiliInteractions.LocateAsync(core, work, action);
                        if (closed) return;
                        if (found == "true")
                        {
                            status.Visibility = Visibility.Collapsed;
                            return;
                        }
                        await Task.Delay(450);
                    }
                    if (!closed) status.Text = "此作品当前未找到对应的 B 站控件。";
                }
                catch (Exception error)
                {
                    if (!(error is COMException || error is InvalidOperationException || error is ArgumentException ||
                        error is WebView2RuntimeNotFoundException))
                        throw;
                    if (!closed) status.Text = "B 站官方作品页暂时无法打开。";
                }
            };
            window.Show();
            return window;
        }
    }
}
