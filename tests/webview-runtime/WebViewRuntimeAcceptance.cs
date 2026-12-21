using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace TwinPlay
{
    internal static class WebViewRuntimeAcceptance
    {
        [STAThread]
        private static int Main(string[] args)
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            int status = 1;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await RunAsync(Path.GetFullPath(args[0]), args.Length > 1 && args[1] == "bootstrapper");
                    Console.WriteLine("PASS");
                    status = 0;
                }
                catch (Exception error) { Console.Error.WriteLine(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
            return status;
        }

        private static async Task RunAsync(string evidence, bool bootstrapper)
        {
            Directory.CreateDirectory(evidence);
            Environment.SetEnvironmentVariable("TWINPLAY_WEBVIEW_DATA", Path.Combine(evidence, "PlatformProfile"));
            Environment.SetEnvironmentVariable("TWINPLAY_DOUYIN_WEBVIEW_DATA", null);
            Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", "--disable-background-networking --mute-audio");

            CheckRegistration();
            await CheckInstallStateAsync();
            await CheckInstallerOrchestrationAsync(evidence);
            if (bootstrapper)
                await Task.Run(() => CheckBootstrapper(evidence));

            var initial = WebViewRuntime.Current.State;
            Check(initial.HasSystemRuntime, "The real runtime scenarios require a host with Evergreen.");
            Check(PlatformWebProfiles.BrowserExecutableFolder == null, "Evergreen must take priority.");
            var system = await WebViewRuntimeInstaller.InstallAndVerifyAsync(Path.Combine(evidence, "RealPreflight"),
                WebViewRuntimeProbe.SystemVersion,
                path => { throw new InvalidOperationException("The test never starts a real installation."); },
                dataDirectory => WebViewRuntimeProbe.VerifyEnvironmentAsync(null, dataDirectory));
            Check(system == initial.SystemVersion, "The SDK must load the detected Evergreen version.");
            Console.WriteLine("REAL detected source={0} system={1} legacy={2}", initial.Source, system, initial.LegacyVersion ?? "none");

            if (initial.LegacyVersion != null)
                await CheckPortableUpgradeAsync(evidence, initial);
        }

        private static void CheckRegistration()
        {
            const string version = "159.0.4402.72";
            Func<RegistryHive, RegistryView, string> userOnly = (hive, view) => hive == RegistryHive.CurrentUser ? version : null;
            Func<RegistryHive, RegistryView, string> machineOnly = (hive, view) =>
                hive == RegistryHive.LocalMachine && view == RegistryView.Registry32 ? version : null;
            Check(WebViewRuntimeProbe.RegisteredSystemVersion(null, version, userOnly) == version, "Per-user Evergreen not recognized.");
            Check(WebViewRuntimeProbe.RegisteredSystemVersion(null, version, machineOnly) == version, "Per-machine Evergreen not recognized.");
            Check(WebViewRuntimeProbe.RegisteredSystemVersion("custom", version, machineOnly) == null, "Fixed override counted as Evergreen.");
            Check(WebViewRuntimeProbe.RegisteredSystemVersion(null, "159.0.4402.32", machineOnly) == null, "A different runtime counted as Evergreen.");
            Check(WebViewRuntimeProbe.RegisteredSystemVersion(null, null, machineOnly) == null, "A registration with no loader result counted as Evergreen.");
            Console.WriteLine("SYNTHETIC registry user/machine, custom override, version mismatch, stale registration passed");
        }

        private static async Task CheckInstallStateAsync()
        {
            var fixture = new WebViewRuntimeState(null, null);
            var signals = new Queue<TaskCompletionSource<string>>();
            var cancel = NewSignal();
            var fail = NewSignal();
            var succeed = NewSignal();
            signals.Enqueue(cancel);
            signals.Enqueue(fail);
            signals.Enqueue(succeed);
            int calls = 0;
            var service = new WebViewRuntimeService(() => fixture, () =>
            {
                Interlocked.Increment(ref calls);
                return signals.Dequeue().Task;
            });
            var observed = new List<WebViewRuntimeInstallState>();
            var dispatcher = Dispatcher.CurrentDispatcher;
            using (service.Subscribe(dispatcher, state =>
            {
                Check(dispatcher.CheckAccess(), "Notification must use the subscribed WPF dispatcher.");
                observed.Add(state.InstallState);
            }))
            {
                Check(!service.State.CanUseWebView && calls == 0, "Startup must not start installation.");
                var first = service.InstallAsync();
                var parallel = await Task.Factory.StartNew(() => service.InstallAsync());
                Check(object.ReferenceEquals(first, parallel), "Concurrent callers received different attempts.");
                Check(service.State.InstallState == WebViewRuntimeInstallState.Installing, "Missing in-progress state.");
                cancel.SetCanceled();
                Check((await first).InstallState == WebViewRuntimeInstallState.Cancelled, "Cancellation was lost.");

                var retry = service.InstallAsync();
                fail.SetException(new InvalidOperationException("synthetic initialization failure"));
                var failure = await retry;
                Check(failure.InstallState == WebViewRuntimeInstallState.Failed && !failure.CanUseWebView &&
                    !string.IsNullOrEmpty(failure.Error), "Failed initialization was published as available.");

                retry = service.InstallAsync();
                Check(!retry.IsCompleted && !service.State.CanUseWebView, "Available before confirmation.");
                succeed.SetResult("159.0.4402.72");
                var success = await retry;
                Check(success.Source == WebViewRuntimeSource.System && success.InstallState == WebViewRuntimeInstallState.Completed,
                    "Validated installation was not published.");
                Check((await service.InstallAsync()) == success && calls == 3, "Completed installation launched again.");
                await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                Check(string.Join(",", observed) == "Installing,Cancelled,Installing,Failed,Installing,Completed",
                    "Notifications arrived out of order.");
            }
            Console.WriteLine("SYNTHETIC missing/cancel/failure/retry/completion passed, attempts={0} dispatcher callbacks={1}", calls, observed.Count);
        }

        private static async Task CheckInstallerOrchestrationAsync(string evidence)
        {
            const string version = "159.0.4402.72";
            var root = Path.Combine(evidence, "SimulatedInstall");
            var enteredProbe = NewSignal();
            var finishProbe = NewSignal();
            int runs = 0;
            Func<string> detect = () => Volatile.Read(ref runs) == 0 ? null : version;
            Action<string> install = path => Interlocked.Increment(ref runs);
            Func<string, Task<string>> verify = dataDirectory =>
            {
                Check(detect() == version, "Runtime must be detected again after installation.");
                enteredProbe.TrySetResult(version);
                return finishProbe.Task;
            };
            var first = WebViewRuntimeInstaller.InstallAndVerifyAsync(root, detect, install, verify);
            await enteredProbe.Task;
            var second = WebViewRuntimeInstaller.InstallAndVerifyAsync(root, detect, install, verify);
            Check(!first.IsCompleted && !second.IsCompleted && runs == 1, "Installation guard was released before verification.");
            finishProbe.SetResult(version);
            Check(await first == version && await second == version && runs == 1,
                "Concurrent independent requests launched the installer twice.");

            bool rejected = false;
            try
            {
                await WebViewRuntimeInstaller.InstallAndVerifyAsync(root, detect, install,
                    dataDirectory => Task.FromResult("159.0.4402.55"));
            }
            catch (WebViewRuntimeInstallException) { rejected = true; }
            Check(rejected && runs == 1, "A version mismatch was accepted or an available runtime was reinstalled.");
            Console.WriteLine("SYNTHETIC installer orchestration: exclusive file guard, post-install redetection, version mismatch passed");
        }

        private static TaskCompletionSource<string> NewSignal()
        {
            return new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static async Task CheckPortableUpgradeAsync(string evidence, WebViewRuntimeState installed)
        {
            var legacyOnly = new WebViewRuntimeService(() => new WebViewRuntimeState(null, installed.LegacyVersion),
                () => WebViewRuntimeProbe.VerifyEnvironmentAsync(null, Path.Combine(evidence, "AfterInstallProbe")));
            var path = PlatformWebProfiles.LegacyBrowserExecutableFolder;
            var webData = PlatformWebProfiles.SharedDirectory;
            var bili = PlatformWebProfiles.NewProfile(true);
            var douyin = PlatformWebProfiles.NewProfile(false);
            PlatformWebProfiles.Select(true, bili);
            PlatformWebProfiles.Select(false, douyin);
            var fixture = Path.Combine(evidence, "Fixture");
            Directory.CreateDirectory(fixture);
            File.WriteAllText(Path.Combine(fixture, "index.html"), "<!doctype html><title>TwinPlay runtime test</title>");
            WebViewRuntime.SetForTesting(legacyOnly);
            try
            {
                Check(legacyOnly.State.Source == WebViewRuntimeSource.Legacy &&
                    PlatformWebProfiles.BrowserExecutableFolder == path, "Legacy fallback not selected.");
                using (var legacy = await FixtureBrowser.OpenAsync(PlatformWebProfiles.BrowserExecutableFolder, webData, fixture, bili))
                {
                    Check(legacy.Version == installed.LegacyVersion, "A different runtime actually opened the legacy fixture.");
                    await legacy.Web.ExecuteScriptAsync("localStorage.setItem('profile-marker', 'preserved')");
                    var result = await legacyOnly.InstallAsync();
                    Check(result.Source == WebViewRuntimeSource.System && result.Version == installed.SystemVersion &&
                        PlatformWebProfiles.BrowserExecutableFolder == null, "Validated availability did not switch new environments to Evergreen.");
                    Check(legacy.Version == installed.LegacyVersion &&
                        await legacy.Web.ExecuteScriptAsync("localStorage.getItem('profile-marker')") == "\"preserved\"",
                        "Availability notification interrupted the active legacy browser.");
                    Console.WriteLine("MIXED legacy-only selection and transition simulated, actual active fixed version={0}",
                        legacy.Version);
                    await legacy.CloseAsync();
                }

                using (var evergreen = await FixtureBrowser.OpenAsync(PlatformWebProfiles.BrowserExecutableFolder, webData, fixture, bili))
                {
                    Check(evergreen.Version == installed.SystemVersion &&
                        await evergreen.Web.ExecuteScriptAsync("localStorage.getItem('profile-marker')") == "\"preserved\"",
                        "Evergreen did not preserve the prior WebView2 profile storage.");
                    Check(PlatformWebProfiles.Current(true) == bili && PlatformWebProfiles.Current(false) == douyin &&
                        File.Exists(Path.Combine(path, "msedgewebview2.exe")), "Fixed runtime or profile selection was altered.");
                    Console.WriteLine("REAL Evergreen version={0}; shared profile state, platform selections and fixed files preserved",
                        evergreen.Version);
                    await evergreen.CloseAsync();
                }
            }
            finally { WebViewRuntime.SetForTesting(null); }
        }

        private static void CheckBootstrapper(string evidence)
        {
            var downloaded = Path.Combine(evidence, "MicrosoftEdgeWebview2Setup.exe");
            WebViewRuntimeInstaller.DownloadBootstrapper(downloaded);
            using (var file = File.OpenRead(downloaded))
            {
                WebViewRuntimeInstaller.VerifyBootstrapper(file);
                Console.WriteLine("REAL Microsoft bootstrapper downloaded and publisher verified, bytes={0}", file.Length);
            }

            var altered = Path.Combine(evidence, "tampered.exe");
            var bytes = File.ReadAllBytes(downloaded);
            bytes[0x2000] ^= 1;
            File.WriteAllBytes(altered, bytes);
            CheckRejected(altered);
            CheckRejected(typeof(WebViewRuntimeAcceptance).Assembly.Location);
            Check(!WebViewRuntimeInstaller.IsDownloadUri(new Uri("http://msedge.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/x/MicrosoftEdgeWebview2Setup.exe")) &&
                !WebViewRuntimeInstaller.IsDownloadUri(new Uri("https://msedge.sf.dl.delivery.mp.microsoft.com.example.invalid/filestreamingservice/files/x/MicrosoftEdgeWebview2Setup.exe")),
                "Unexpected installer origin accepted.");
            Console.WriteLine("NEGATIVE tampered/unsigned signature and HTTP/unapproved host rejected");
        }

        private static void CheckRejected(string path)
        {
            using (var file = File.OpenRead(path))
            {
                try { WebViewRuntimeInstaller.VerifyBootstrapper(file); }
                catch (WebViewRuntimeInstallException) { return; }
            }
            throw new InvalidOperationException("An invalid publisher signature was accepted.");
        }

        private static void Check(bool valid, string message)
        {
            if (!valid)
                throw new InvalidOperationException(message);
        }

        private sealed class FixtureBrowser : IDisposable
        {
            private readonly HwndSource surface;
            private readonly CoreWebView2Controller controller;
            private readonly TaskCompletionSource<bool> exited = new TaskCompletionSource<bool>();
            private bool closed;

            private FixtureBrowser(HwndSource surface, CoreWebView2Controller controller, CoreWebView2Environment environment)
            {
                this.surface = surface;
                this.controller = controller;
                Version = environment.BrowserVersionString;
                environment.BrowserProcessExited += delegate { exited.TrySetResult(true); };
            }

            internal string Version { get; private set; }
            internal CoreWebView2 Web { get { return controller.CoreWebView2; } }

            internal static async Task<FixtureBrowser> OpenAsync(string folder, string data, string fixture, string profile)
            {
                var surface = new HwndSource(new HwndSourceParameters("TwinPlay fixture")
                {
                    Width = 1,
                    Height = 1,
                    WindowStyle = unchecked((int)0x80000000),
                    ExtendedWindowStyle = 0x08000080
                });
                FixtureBrowser browser = null;
                try
                {
                    var environment = await CoreWebView2Environment.CreateAsync(folder, data);
                    var controller = await environment.CreateCoreWebView2ControllerAsync(surface.Handle,
                        PlatformWebProfiles.Options(environment, profile));
                    browser = new FixtureBrowser(surface, controller, environment);
                    controller.IsVisible = false;
                    var loaded = new TaskCompletionSource<bool>();
                    browser.Web.NavigationCompleted += (sender, args) => loaded.TrySetResult(args.IsSuccess);
                    browser.Web.SetVirtualHostNameToFolderMapping("fixture.twinplay.invalid", fixture, CoreWebView2HostResourceAccessKind.Deny);
                    browser.Web.Navigate("https://fixture.twinplay.invalid/index.html");
                    Check(await Task.WhenAny(loaded.Task, Task.Delay(10000)) == loaded.Task && await loaded.Task, "Fixture navigation failed.");
                    return browser;
                }
                catch
                {
                    if (browser != null)
                        browser.Dispose();
                    else
                        surface.Dispose();
                    throw;
                }
            }

            internal async Task CloseAsync()
            {
                Dispose();
                Check(await Task.WhenAny(exited.Task, Task.Delay(10000)) == exited.Task, "Browser did not release the prior data folder.");
            }

            public void Dispose()
            {
                if (closed)
                    return;
                closed = true;
                controller.Close();
                surface.Dispose();
            }
        }
    }

    // Compile the production runtime units directly into the test executable.
    internal static class RoomLog
    {
        internal static void Write(string message) { Console.WriteLine(message); }
    }
}
