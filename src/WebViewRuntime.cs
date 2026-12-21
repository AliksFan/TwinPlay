using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace TwinPlay
{
    internal enum WebViewRuntimeSource { None, System, Legacy }
    internal enum WebViewRuntimeInstallState { NotStarted, Installing, Cancelled, Failed, Completed }

    internal sealed class WebViewRuntimeState
    {
        public WebViewRuntimeState(string systemVersion, string legacyVersion,
            WebViewRuntimeInstallState installState = WebViewRuntimeInstallState.NotStarted, string error = null)
        {
            SystemVersion = systemVersion;
            LegacyVersion = legacyVersion;
            InstallState = installState;
            Error = error;
        }

        public string SystemVersion { get; private set; }
        public string LegacyVersion { get; private set; }
        public WebViewRuntimeInstallState InstallState { get; private set; }
        public string Error { get; private set; }
        public bool HasSystemRuntime { get { return !string.IsNullOrEmpty(SystemVersion); } }
        public bool CanUseWebView { get { return Source != WebViewRuntimeSource.None; } }
        public string Version { get { return HasSystemRuntime ? SystemVersion : LegacyVersion; } }

        public WebViewRuntimeSource Source
        {
            get
            {
                if (HasSystemRuntime)
                    return WebViewRuntimeSource.System;
                return string.IsNullOrEmpty(LegacyVersion) ? WebViewRuntimeSource.None : WebViewRuntimeSource.Legacy;
            }
        }
    }

    internal interface IWebViewRuntimeService
    {
        WebViewRuntimeState State { get; }

        // Delivers subsequent snapshots asynchronously on the supplied WPF dispatcher.
        IDisposable Subscribe(Dispatcher dispatcher, Action<WebViewRuntimeState> observer);

        // User-initiated only. Concurrent calls share one attempt, including its final result.
        Task<WebViewRuntimeState> InstallAsync();
    }

    internal static class WebViewRuntime
    {
        private static readonly Lazy<IWebViewRuntimeService> Production = new Lazy<IWebViewRuntimeService>(() =>
            new WebViewRuntimeService(WebViewRuntimeProbe.Detect, WebViewRuntimeInstaller.InstallAndVerifyAsync));
        private static IWebViewRuntimeService testService;

        internal static IWebViewRuntimeService Current
        {
            get { return Volatile.Read(ref testService) ?? Production.Value; }
        }

        // Isolated in-process tests install their service before constructing any views.
        internal static void SetForTesting(IWebViewRuntimeService service)
        {
            Volatile.Write(ref testService, service);
        }
    }
}
