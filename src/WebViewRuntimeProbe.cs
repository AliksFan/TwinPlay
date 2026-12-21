using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace TwinPlay
{
    internal static class WebViewRuntimeProbe
    {
        private const string EvergreenClient = @"Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

        internal static WebViewRuntimeState Detect()
        {
            return new WebViewRuntimeState(SystemVersion(), LegacyVersion(PlatformWebProfiles.LegacyBrowserExecutableFolder));
        }

        internal static string SystemVersion()
        {
            // Confirm that the SDK's normal choice matches a registered Evergreen
            // runtime. A preview Edge channel or a fixed-version override is not Evergreen.
            return RegisteredSystemVersion(Environment.GetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER"),
                AvailableVersion(null), ReadRegistration);
        }

        internal static string RegisteredSystemVersion(string folder, string available,
            Func<RegistryHive, RegistryView, string> registration)
        {
            if (!string.IsNullOrEmpty(folder) || available == null)
                return null;
            var machine = registration(RegistryHive.LocalMachine, RegistryView.Registry32);
            var user = registration(RegistryHive.CurrentUser, RegistryView.Default);
            return string.Equals(available, machine, StringComparison.Ordinal) ||
                string.Equals(available, user, StringComparison.Ordinal) ? available : null;
        }

        private static string ReadRegistration(RegistryHive hive, RegistryView view)
        {
            try
            {
                using (var root = RegistryKey.OpenBaseKey(hive, view))
                using (var key = root.OpenSubKey(EvergreenClient))
                    return key == null ? null : ValidVersion(key.GetValue("pv") as string);
            }
            catch (Exception error)
            {
                if (!(error is UnauthorizedAccessException || error is System.Security.SecurityException || error is IOException))
                    throw;
                RoomLog.Write("WEBVIEW2_REGISTRY_ERROR " + error.GetType().Name);
                return null;
            }
        }

        internal static string LegacyVersion(string folder)
        {
            var browser = Path.Combine(folder, "msedgewebview2.exe");
            if (!File.Exists(browser) || !File.Exists(Path.Combine(folder, "msedge.dll")))
                return null;
            var available = AvailableVersion(folder);
            if (available == null)
                return null;
            try
            {
                var version = ValidVersion(FileVersionInfo.GetVersionInfo(browser).ProductVersion);
                return version == available ? version : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static string AvailableVersion(string folder)
        {
            try { return ValidVersion(CoreWebView2Environment.GetAvailableBrowserVersionString(folder)); }
            catch (Exception error)
            {
                if (error is WebView2RuntimeNotFoundException || error is COMException || error is InvalidOperationException ||
                    error is DllNotFoundException || error is BadImageFormatException)
                    return null;
                throw;
            }
        }

        private static string ValidVersion(string value)
        {
            Version version;
            return Version.TryParse(value, out version) && version.Major > 0 && version.Revision >= 0 ? version.ToString() : null;
        }

        internal static Task<string> VerifyEnvironmentAsync(string folder, string dataDirectory)
        {
            var complete = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                dispatcher.BeginInvoke(new Action(async () =>
                {
                    var timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = TimeSpan.FromSeconds(25) };
                    timer.Tick += delegate
                    {
                        complete.TrySetException(new TimeoutException("WebView2 environment initialization timed out."));
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    };
                    timer.Start();
                    string version = null;
                    try
                    {
                        var options = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
                        options.ReleaseChannels = CoreWebView2ReleaseChannels.Stable;
                        var environment = await CoreWebView2Environment.CreateAsync(folder, dataDirectory, options);
                        var userData = Path.GetFullPath(environment.UserDataFolder).TrimEnd(Path.DirectorySeparatorChar);
                        var expected = Path.GetFullPath(dataDirectory).TrimEnd(Path.DirectorySeparatorChar);
                        if (!string.Equals(userData, expected, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("A WebView2 policy redirected the probe profile.");
                        using (var surface = new HwndSource(new HwndSourceParameters("TwinPlay WebView2 check")
                        {
                            Width = 1,
                            Height = 1,
                            WindowStyle = unchecked((int)0x80000000),
                            ExtendedWindowStyle = 0x08000080
                        }))
                        {
                            var controller = await environment.CreateCoreWebView2ControllerAsync(surface.Handle);
                            try
                            {
                                controller.IsVisible = false;
                                if (controller.CoreWebView2 == null)
                                    throw new InvalidOperationException("WebView2 controller did not initialize.");
                                version = ValidVersion(environment.BrowserVersionString);
                            }
                            finally { controller.Close(); }
                        }
                        if (version == null)
                            throw new InvalidOperationException("WebView2 runtime version is invalid.");
                        complete.TrySetResult(version);
                    }
                    catch (Exception error) { complete.TrySetException(error); }
                    finally
                    {
                        timer.Stop();
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    }
                }));
                Dispatcher.Run();
            }) { IsBackground = true, Name = "TwinPlay WebView2 check" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            return complete.Task;
        }
    }
}
