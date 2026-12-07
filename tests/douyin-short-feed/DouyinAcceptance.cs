using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

internal static class DouyinAcceptance
{
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static Assembly product;
    private static Grid surface;
    private static string output;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            var launch = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "login-launch.txt");
            if (File.Exists(launch))
                args = File.ReadAllLines(launch);
        }
        if (args.Length != 6)
            return 2;

        output = args[1];
        var anonymous = args[5] == "-";
        Environment.SetEnvironmentVariable("TWINPLAY_WEBVIEW_DATA", anonymous ? Path.Combine(output, "profile") : args[5]);
        Environment.SetEnvironmentVariable("TWINPLAY_DOUYIN_WEBVIEW_DATA", anonymous ? Path.Combine(output, "douyin-profile") : args[5]);
        Environment.SetEnvironmentVariable("TWINPLAY_LOG_DIR", Path.Combine(output, "logs"));
        var interactive = args[2] == "login";
        if (!interactive && anonymous)
            Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", "--mute-audio");
        product = Assembly.LoadFrom(args[0]);
        surface = new Grid();
        var application = new Application();
        var window = new Window { Content = surface, Width = 1420, Height = 960,
            Title = interactive ? "TwinPlay · 抖音官方登录" : "TwinPlay · 抖音接入验收", ShowActivated = interactive };
        window.Loaded += async delegate
        {
            try
            {
                if (interactive)
                {
                    await OpenLogin();
                    return;
                }
                if (args[2] == "source") await RunSource(args[4]);
                else if (args[2] == "gates") await RunGates();
                else if (args[2] == "viewer") await RunViewer(args[3]);
                else if (args[2] == "recovery") await RunRecovery(args[3]);
                else if (args[2] == "login-refresh") await RunLoginRefresh();
                else throw new ArgumentException("Unknown role.");
                Log(new { passed = true, role = args[2] });
                application.Shutdown(0);
            }
            catch (Exception error)
            {
                Log(new { passed = false, role = args[2], error = error.ToString() });
                application.Shutdown(1);
            }
        };
        return application.Run(window);
    }

    private static async Task RunSource(string channel)
    {
        using (var feed = New("DouyinFeed"))
        {
            Show(feed);
            await OpenChannel(feed, channel);
            var ids = new string[3];
            for (var i = 0; i < ids.Length; i++)
            {
                var result = await Call(feed, "NextAsync", CancellationToken.None);
                var work = Field(result, "Work");
                if (work == null)
                    throw new InvalidOperationException(Field(result, "Status") + " " + Field(result, "Message"));
                ids[i] = (string)Property(work, "Id");
                if (Array.IndexOf(ids, ids[i]) != i)
                    throw new InvalidOperationException("Duplicate work " + ids[i]);
                Log(new { selected = channel, index = i, id = ids[i], url = Property(work, "Url") });
            }
            File.WriteAllLines(Path.Combine(output, "works.txt"), ids);
        }
    }

    private static async Task RunGates()
    {
        using (var feed = New("DouyinFeed"))
        {
            Show(feed);
            foreach (var name in new[] { "Recommend", "Following", "Nearby" })
            {
                await OpenChannel(feed, name);
                var result = await Call(feed, "NextAsync", CancellationToken.None);
                var status = Field(result, "Status").ToString();
                Log(new { channel = name, status, text = Field(result, "Message") });
                if (Field(result, "Work") != null)
                    throw new InvalidOperationException("Anonymous browser returned a work from a personal source.");
            }
        }
    }

    private static async Task RunViewer(string list)
    {
        AssertInvalidUrl("https://www.douyin.com.attacker.invalid/video/7712737964660477224");
        AssertInvalidUrl("https://www.douyin.com@attacker.invalid/video/7712737964660477224");
        AssertInvalidUrl("https://www.douyin.com/note/7712737964660477224");
        using (var player = New("DouyinPlayer"))
        using (var interactive = New("DouyinInteractions"))
        {
            var ids = File.ReadAllLines(list);
            foreach (var id in ids)
            {
                var work = Parse(id);
                Show(player);
                var opened = (bool)await Call(player, "OpenAsync", work);
                Log(new { id, navigating = opened, error = Property(player, "Error") });
                var paused = await WaitFor(player, 3, false, 1, sample =>
                    (bool)Property(sample, "Paused") && Math.Abs(Position(sample) - 3) < 0.2);
                var startFrames = (int)Property(paused, "Frames");
                var start = DateTime.UtcNow;
                var moving = await WaitFor(player, 3, true, 2, sample =>
                    !(bool)Property(sample, "Paused") && Position(sample) > 3.6 &&
                    (int)Property(sample, "Frames") > startFrames, start);
                var duration = (double)Property(moving, "Duration");
                var end = await WaitFor(player, Math.Max(0, duration - 0.8), true, 3,
                    sample => (bool)Property(sample, "Ended"), DateTime.UtcNow);
                var loop = await WaitFor(player, 0, false, 4, sample => Position(sample) < 0.3 &&
                    !(bool)Property(sample, "Ended") && (bool)Property(sample, "Paused"));
                if ((string)Property(loop, "WorkId") != id)
                    throw new InvalidOperationException("Unexpected work identity.");
                Log(new { id, pause = paused, play = moving, end, rewind = loop });

                Show(interactive);
                await Call(interactive, "OpenAsync", work);
                var interactions = await WaitForInteractions(interactive);
                var comments = (bool)await Call(interactive, "ShowCommentsAsync");
                var visibleComments = comments ? await WaitForComments(interactive) : 0;
                Log(new { id, interactions, comments, visibleComments, copy = Property(interactive, "CopyUrl") });
            }
        }
    }

    private static async Task RunRecovery(string list)
    {
        var ids = File.ReadAllLines(list);
        using (var player = New("DouyinPlayer"))
        {
            Show(player);
            await Call(player, "OpenAsync", Parse(ids[0]));
            await WaitFor(player, 3, false, 1, sample => WorkIs(sample, ids[0]) && Math.Abs(Position(sample) - 3) < .2);
            await Call(player, "OpenAsync", Parse(ids[1]));
            await WaitFor(player, 12, false, 2, sample => WorkIs(sample, ids[1]) && Math.Abs(Position(sample) - 12) < .2);
            var stableAfter = DateTime.UtcNow.AddSeconds(2.5);
            await WaitFor(player, 12, false, 2, sample => WorkIs(sample, ids[1]) && DateTime.UtcNow >= stableAfter);
            await ExecutePage(player, "history.replaceState(null, '', '/jingxuan')");
            await Task.Delay(250);
            var intermediateError = Property(player, "Error");
            Log(new { check = "official page route drift", intermediateError });
            if (intermediateError != null)
                throw new InvalidOperationException("Transient drift became terminal while opening the same work.");
            var recovered = await WaitFor(player, 18, false, 3, sample => WorkIs(sample, ids[1]) && Math.Abs(Position(sample) - 18) < .2);
            var address = (string)await ExecutePage(player, "location.pathname + location.search");
            Log(new { check = "same work recovered", address, recovered });

            await ExecutePage(player, "setTimeout(() => location.assign('/video/" + ids[1] + "'), 0)");
            await Task.Delay(350);
            await WaitFor(player, 19, false, 4, sample => WorkIs(sample, ids[1]) && Math.Abs(Position(sample) - 19) < .2);
            var direct = (string)await ExecutePage(player, "location.pathname + location.search");
            if (direct != "/video/" + ids[1]) throw new InvalidOperationException("The same-work detail page was not retained.");
            Log(new { check = "same work official detail accepted after modal", address = direct });

            await ExecutePage(player, "history.replaceState(null, '', '/jingxuan')");
            await Task.Delay(200);
            var pending = Call(player, "StepAsync", 23d, false, 4L, 1d, 0d, true);
            await Call(player, "OpenAsync", Parse(ids[0]));
            var stale = await pending;
            if (stale != null) throw new InvalidOperationException("An old work returned a sample after the new open.");
            await WaitFor(player, 4, false, 5, sample => WorkIs(sample, ids[0]) && Math.Abs(Position(sample) - 4) < .2);
            await Task.Delay(500);
            var current = await WaitFor(player, 4, false, 5, sample => WorkIs(sample, ids[0]));
            Log(new { check = "old recovery invalidated", current });

            var previousPageRead = Call(player, "StepAsync", 25d, false, 6L, 1d, 0d, true);
            await Call(player, "OpenAsync", Parse(ids[1]));
            if (await previousPageRead != null) throw new InvalidOperationException("A late DOM sample escaped the old work.");
            var latest = await WaitFor(player, 6, false, 7, sample => WorkIs(sample, ids[1]) && Math.Abs(Position(sample) - 6) < .2);
            Log(new { check = "old DOM sample invalidated", latest });
        }
        using (var interactive = New("DouyinInteractions"))
        {
            Show(interactive);
            await Call(interactive, "OpenAsync", Parse(ids[1]));
            await WaitForInteractions(interactive);
            await ExecutePage(interactive, "history.replaceState(null, '', '/jingxuan')");
            await Task.Delay(250);
            if (Property(interactive, "Error") != null)
                throw new InvalidOperationException("Interactions treated the same transient route loss as terminal.");
            var current = await WaitForInteractions(interactive);
            if (!WorkIs(current, ids[1])) throw new InvalidOperationException("Interactions recovered a different work.");
            Log(new { check = "interaction route recovered", current });
        }
    }

    private static async Task RunLoginRefresh()
    {
        using (var original = New("DouyinFeed"))
        using (var official = New("DouyinFeed"))
        {
            Show(original);
            await OpenChannel(original, "Following");
            var first = await Call(original, "NextAsync", CancellationToken.None);
            RequireStatus(first, "Ready");
            const string marker = "twinplay-probe-login";
            await ExecutePage(original, "(() => { const b=document.createElement('button');b.id='" + marker +
                "';b.textContent='登录';document.body.prepend(b); })()");
            RequireStatus(await Call(original, "NextAsync", CancellationToken.None), "LoginRequired");
            var popup = new Window { Width = 1420, Height = 960, ShowActivated = false, Content = Property(official, "View") };
            popup.Show();
            await OpenChannel(official, "Following");
            RequireStatus(await Call(official, "NextAsync", CancellationToken.None), "Ready");
            popup.Close();
            var refreshed = await Call(original, "NextAsync", CancellationToken.None);
            RequireStatus(refreshed, "Ready");
            if ((bool)await ExecutePage(original, "!!document.getElementById('" + marker + "')"))
                throw new InvalidOperationException("The cached feed did not reopen after the login gate.");
            Log(new { check = "login gate refresh after opening separate official view", refreshed = true });

            var currentId = (string)Property(Field(refreshed, "Work"), "Id");
            var changed = await ExecutePage(original,
                "(() => { const avatar=document.querySelector('#douyin-header [data-e2e=\"live-avatar\"] img');" +
                " const active=document.querySelector('[data-e2e=\"feed-active-video\"]'); if(!avatar) return null;" +
                " avatar.removeAttribute('srcset'); avatar.src='/favicon.ico?twinplay-probe-account'; return active?.getAttribute('data-e2e-vid'); })()");
            if (!string.Equals(currentId, changed as string, StringComparison.Ordinal))
                throw new InvalidOperationException("The account-change fixture lost the original active work.");
            var newCursor = await Call(original, "NextAsync", CancellationToken.None);
            RequireStatus(newCursor, "Ready");
            if ((string)Property(Field(newCursor, "Work"), "Id") != currentId)
                throw new InvalidOperationException("The new account marker inherited the old cursor.");
            var pending = Call(original, "NextAsync", CancellationToken.None);
            original.GetType().GetMethod("InvalidateSession").Invoke(original, null);
            RequireStatus(await pending, "Canceled");
            RequireStatus(await Call(original, "NextAsync", CancellationToken.None), "Ready");
            Log(new { check = "cursor reset and old pending fetch invalidated", reset = true });
        }
    }

    private static void RequireStatus(object result, string expected)
    {
        var status = Field(result, "Status").ToString();
        if (status != expected) throw new InvalidOperationException("Expected " + expected + ", got " + status + ".");
    }

    private static bool WorkIs(object sample, string id)
    {
        return (string)Property(sample, "WorkId") == id;
    }

    private static async Task<object> ExecutePage(IDisposable owner, string script)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var browser = owner.GetType().GetField("browser", flags).GetValue(owner);
        var coreField = browser.GetType().GetField("core", flags);
        if (coreField == null)
        {
            browser = browser.GetType().GetField("browser", flags).GetValue(browser);
            coreField = browser.GetType().GetField("core", flags);
        }
        var result = await Call(coreField.GetValue(browser), "ExecuteScriptAsync", script);
        return Json.DeserializeObject((string)result);
    }

    private static async Task<object> WaitFor(IDisposable player, double position, bool play, long serial,
        Func<object, bool> check, DateTime? start = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(48);
        object last = null;
        do
        {
            var seconds = play && start.HasValue ? position + (DateTime.UtcNow - start.Value).TotalSeconds : position;
            last = await Call(player, "StepAsync", seconds, play, serial, 1d, 0d, true);
            if (last != null && (bool)Property(last, "Ready") && check(last))
                return last;
            await Task.Delay(180);
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException("Playback serial " + serial + ": " + Property(player, "Error") + " " + Json.Serialize(last));
    }

    private static async Task<object> WaitForInteractions(IDisposable interactive)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        do
        {
            var result = await Call(interactive, "ReadAsync");
            if (result != null && (bool)Property(result, "Ready"))
                return result;
            await Task.Delay(250);
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException("Interaction page identity could not be verified. " + Property(interactive, "Error"));
    }

    private static async Task<int> WaitForComments(IDisposable interactive)
    {
        var deadline = DateTime.UtcNow.AddSeconds(7);
        do
        {
            var result = await Call(interactive, "ReadAsync");
            if (result != null && (int)Property(result, "VisibleComments") > 0)
                return (int)Property(result, "VisibleComments");
            await Task.Delay(250);
        } while (DateTime.UtcNow < deadline);
        return 0;
    }

    private static async Task OpenLogin()
    {
        var feed = New("DouyinFeed");
        var window = Window.GetWindow(surface);
        window.Closed += delegate { feed.Dispose(); };
        var layout = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Top);
        layout.Children.Add(buttons);
        foreach (var channel in new[] { new[] { "Recommend", "推荐" }, new[] { "Following", "关注" },
            new[] { "Nearby", "同城" }, new[] { "Featured", "精选" } })
        {
            var button = new Button { Content = channel[1], Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(4) };
            button.Click += async delegate { await OpenChannel(feed, channel[0]); };
            buttons.Children.Add(button);
        }
        layout.Children.Add((FrameworkElement)Property(feed, "View"));
        surface.Children.Add(layout);
        await OpenChannel(feed, "Following");
    }

    private static Task<object> OpenChannel(IDisposable feed, string name)
    {
        return Call(feed, "OpenAsync", Enum.Parse(product.GetType("TwinPlay.DouyinChannel", true), name));
    }

    private static double Position(object sample) { return (double)Property(sample, "Position"); }

    private static object Parse(string id)
    {
        var args = new object[] { id, null };
        var parsed = (bool)product.GetType("TwinPlay.DouyinWork", true).GetMethod("TryParse").Invoke(null, args);
        return parsed ? args[1] : null;
    }

    private static void AssertInvalidUrl(string url)
    {
        if (Parse(url) != null)
            throw new InvalidOperationException("Accepted a non-work URL.");
    }

    private static void Show(IDisposable browser)
    {
        surface.Children.Clear();
        surface.Children.Add((FrameworkElement)Property(browser, "View"));
    }

    private static IDisposable New(string name)
    {
        return (IDisposable)Activator.CreateInstance(product.GetType("TwinPlay." + name, true));
    }

    private static object Field(object instance, string name) { return instance.GetType().GetField(name).GetValue(instance); }
    private static object Property(object instance, string name) { return instance.GetType().GetProperty(name).GetValue(instance, null); }

    private static async Task<object> Call(object instance, string name, params object[] args)
    {
        var task = (Task)instance.GetType().GetMethod(name).Invoke(instance, args);
        await task;
        return Property(task, "Result");
    }

    private static void Log(object entry)
    {
        File.AppendAllText(Path.Combine(output, "result.ndjson"), Json.Serialize(entry) + Environment.NewLine);
    }
}
