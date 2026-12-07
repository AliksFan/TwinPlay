using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

internal static class WorkSocialFixture
{
    private const string Bili = "https://www.bilibili.com/video/BV1Kb411W75N/?p=2";
    private const string Bangumi = "https://www.bilibili.com/bangumi/play/ep29096";
    private const string Douyin = "https://www.douyin.com/jingxuan?modal_id=7516480886684568891";
    private const string DouyinDetail = "https://www.douyin.com/video/7516480886684568891";
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application();
        var view = new WebView2();
        var window = new Window { Content = view, Width = 960, Height = 640, ShowActivated = false };
        window.Loaded += async delegate
        {
            var output = Path.Combine(args[0], "fixture.ndjson");
            try
            {
                var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(args[0], "profile"));
                await view.EnsureCoreWebView2Async(environment);
                var core = view.CoreWebView2;
                string fixture = File.ReadAllText(Path.Combine(args[1], "WorkSocialFixture.html"));
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += delegate(object sender, CoreWebView2WebResourceRequestedEventArgs e)
                {
                    bool allowed = e.Request.Uri == Bili || e.Request.Uri == Bangumi ||
                        e.Request.Uri == Douyin || e.Request.Uri == DouyinDetail;
                    e.Response = environment.CreateWebResourceResponse(
                        new MemoryStream(allowed ? Encoding.UTF8.GetBytes(fixture) : new byte[0]), allowed ? 200 : 403,
                        allowed ? "OK" : "Forbidden", "Content-Type: text/html; charset=UTF-8");
                };
                string common = Read(args[2], "WorkSocial.js");
                string adapters = Read(args[2], "BilibiliInteractions.js");
                string douyin = Read(args[2], "DouyinPage.js");
                string commonTests = File.ReadAllText(Path.Combine(args[1], "WorkSocialFixture.js"));

                await core.AddScriptToExecuteOnDocumentCreatedAsync(Read(args[2], "BilibiliPlayer.js"));

                foreach (var url in new[] { Bili, Bangumi, Douyin, DouyinDetail })
                {
                    await Open(core, url);
                    var result = await core.ExecuteScriptAsync("(() => { const social = " + common +
                        "; const bili = " + adapters + "; const douyin = " + douyin + "; return (" + commonTests + ")(" +
                        "social,bili,douyin); })()");
                    Verify(result, output);

                    window.Width = 420;
                    window.Height = 720;
                    await Task.Delay(300);
                    var narrow = await core.ExecuteScriptAsync("window.fixtureMeasure()");
                    Verify(narrow, output);
                    window.Width = 960;
                    window.Height = 640;
                }
                app.Shutdown(0);
            }
            catch (Exception error)
            {
                File.AppendAllText(output, error + Environment.NewLine);
                app.Shutdown(1);
            }
        };
        window.Closed += delegate { view.Dispose(); };
        return app.Run(window);
    }

    private static string Read(string directory, string file)
    {
        return File.ReadAllText(Path.Combine(directory, file)).TrimEnd();
    }

    private static async Task Open(CoreWebView2 core, string url)
    {
        var loaded = new TaskCompletionSource<bool>();
        EventHandler<CoreWebView2NavigationCompletedEventArgs> complete =
            (sender, args) => loaded.TrySetResult(args.IsSuccess && core.Source == url);
        core.NavigationCompleted += complete;
        try
        {
            core.Navigate(url);
            var finished = await Task.WhenAny(loaded.Task, Task.Delay(10000));
            if (finished != loaded.Task || !await loaded.Task)
                throw new InvalidOperationException("Fixture failed to load " + url);
        }
        finally { core.NavigationCompleted -= complete; }
    }

    private static void Verify(string result, string output)
    {
        File.AppendAllText(output, result + Environment.NewLine);
        var data = Json.Deserialize<FixtureResult>(result);
        if (data == null || !data.Ok)
            throw new InvalidOperationException("Social fixture assertion failed. See " + output);
    }

    public sealed class FixtureResult
    {
        public bool Ok { get; set; }
    }
}
