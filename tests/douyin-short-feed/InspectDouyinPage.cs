using System;
using System.IO;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

internal static class InspectDouyinPage
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 6)
            return 2;
        var app = new Application();
        var view = new WebView2();
        var window = new Window { Content = view, Width = 1440, Height = 980, ShowActivated = false };
        window.Loaded += async delegate
        {
            var path = Path.Combine(args[0], "pages.ndjson");
            try
            {
                var anonymous = args[2] == "-";
                var profile = anonymous ? Path.Combine(args[0], "profile") : args[2];
                var options = new CoreWebView2EnvironmentOptions(anonymous
                    ? "--mute-audio --autoplay-policy=no-user-gesture-required"
                    : "--autoplay-policy=no-user-gesture-required");
                var environment = await CoreWebView2Environment.CreateAsync(null, profile, options);
                File.AppendAllText(path, "runtime=" + environment.BrowserVersionString + Environment.NewLine);
                await view.EnsureCoreWebView2Async(environment);
                var core = view.CoreWebView2;
                core.IsMuted = true;
                core.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs e) { e.Handled = true; };
                core.PermissionRequested += delegate(object sender, CoreWebView2PermissionRequestedEventArgs e) { e.State = CoreWebView2PermissionState.Deny; };
                var script = File.ReadAllText(args[1]);
                var json = new JavaScriptSerializer();
                for (var i = 5; i < args.Length; i++)
                {
                    var done = new TaskCompletionSource<bool>();
                    EventHandler<CoreWebView2NavigationCompletedEventArgs> completed = (sender, e) =>
                    {
                        File.AppendAllText(path, string.Format("http={0} status={1}\r\n", e.HttpStatusCode, e.WebErrorStatus));
                        done.TrySetResult(e.IsSuccess);
                    };
                    core.NavigationCompleted += completed;
                    File.AppendAllText(path, "requested=" + args[i] + Environment.NewLine);
                    core.Navigate(args[i]);
                    await Task.WhenAny(done.Task, Task.Delay(12000));
                    core.NavigationCompleted -= completed;
                    await Task.Delay(3000);
                    for (var sample = 0; sample < int.Parse(args[3]); sample++)
                    {
                        if (sample > 0)
                            await Task.Delay(2300);
                        var result = await core.ExecuteScriptAsync(script);
                        File.AppendAllText(path, result + Environment.NewLine);
                        if (args[4] != "-" && result != "null")
                        {
                            var fields = json.Deserialize<Dictionary<string, object>>(result);
                            object x;
                            object y;
                            if (fields.TryGetValue("scrollX", out x) && fields.TryGetValue("scrollY", out y))
                            {
                                if (args[4] == "click")
                                {
                                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", json.Serialize(new
                                    {
                                        type = "mousePressed", x, y, button = "left", clickCount = 1
                                    }));
                                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", json.Serialize(new
                                    {
                                        type = "mouseReleased", x, y, button = "left", clickCount = 1
                                    }));
                                }
                                else
                                {
                                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", json.Serialize(new
                                    {
                                        type = "mouseWheel", x, y, deltaX = 0, deltaY = 620
                                    }));
                                }
                            }
                        }
                    }
                }
                app.Shutdown(0);
            }
            catch (Exception error)
            {
                File.AppendAllText(path, error.ToString() + Environment.NewLine);
                app.Shutdown(1);
            }
        };
        window.Closed += delegate { view.Dispose(); };
        return app.Run(window);
    }
}
