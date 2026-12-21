using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal sealed class DouyinWebView : IDisposable
    {
        private static Task<CoreWebView2Environment> dedicatedEnvironment;
        private static readonly Lazy<string> Script = new Lazy<string>(() =>
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("TwinPlay.DouyinPage.js")))
                return reader.ReadToEnd();
        });

        private readonly WebView2 view = new WebView2();
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly Func<Uri, bool> allowed;
        private readonly bool suppressPlayback, openOfficialLinks;
        private readonly Action<string> mediaInput;
        private readonly string accountProfile;
        private CoreWebView2 core;
        private Task initialization;
        private TaskCompletionSource<bool> attached;
        private ulong? navigation;
        private bool navigating;
        private bool disposed;
        private int generation;
        private int sourceRevision;
        private string pendingAddress;

        public FrameworkElement View { get { return view; } }
        public string Error { get; private set; }
        public int StatusCode { get; private set; }
        public Uri Address { get; private set; }
        public bool IsLoading { get { return navigating; } }
        public int SourceStamp { get { return !disposed && !navigating && Error == null ? sourceRevision : 0; } }
        public event Action<int> ShortcutInput;

        public DouyinWebView(string name, Func<Uri, bool> allowed, bool suppressPlayback = false,
            bool openOfficialLinks = false, Action<string> mediaInput = null, string accountProfile = null)
        {
            this.allowed = allowed;
            this.suppressPlayback = suppressPlayback;
            this.openOfficialLinks = openOfficialLinks;
            this.mediaInput = mediaInput;
            this.accountProfile = accountProfile;
            view.CoreWebView2InitializationCompleted += (sender, args) =>
            {
                if (args.IsSuccess && !disposed)
                    view.CoreWebView2.IsMuted = true;
            };
            view.DefaultBackgroundColor = System.Drawing.Color.FromArgb(8, 9, 10);
            WebViewerInput.EnableIme(view);
            AutomationProperties.SetName(view, name);
        }

        public async Task<bool> NavigateAsync(string address, bool refresh = false)
        {
            if (disposed)
                return false;
            var revision = ++generation;
            Error = null;
            StatusCode = 0;
            navigation = null;
            pendingAddress = address;
            navigating = true;
            try
            {
                if (initialization == null)
                    initialization = InitializeAsync();
                await initialization;
                if (disposed || revision != generation)
                    return false;
                core.IsMuted = true;
                if (refresh)
                    core.NavigateWithWebResourceRequest(core.Environment.CreateWebResourceRequest(address, "GET", null, "Cache-Control: no-cache"));
                else
                    core.Navigate(address);
                return true;
            }
            catch (Exception error)
            {
                if (!IsBrowserError(error) && !(error is IOException))
                    throw;
                if (disposed || revision != generation)
                    return false;
                if (core == null)
                    initialization = null;
                pendingAddress = null;
                navigating = false;
                Error = error is WebView2RuntimeNotFoundException
                    ? "请安装 Microsoft Edge WebView2 Runtime 后重新打开抖音。"
                    : "无法打开抖音页面，请检查 WebView2 和网络后重试。";
                return false;
            }
        }

        private async Task InitializeAsync()
        {
            if (!view.IsLoaded)
            {
                attached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                view.Loaded += OnViewLoaded;
                await attached.Task;
                view.Loaded -= OnViewLoaded;
                attached = null;
            }
            if (disposed)
                return;
            var profile = accountProfile ?? PlatformWebProfiles.Current(false);
            var environment = await GetAccountEnvironmentAsync();
            if (disposed)
                return;
            try { await view.EnsureCoreWebView2Async(environment, PlatformWebProfiles.Options(environment, profile)); }
            catch
            {
                if (string.IsNullOrWhiteSpace(PlatformWebProfiles.DouyinOverride))
                    BilibiliBrowser.DiscardEnvironment(environment);
                else if (dedicatedEnvironment != null && dedicatedEnvironment.Status == TaskStatus.RanToCompletion &&
                    dedicatedEnvironment.Result == environment)
                    dedicatedEnvironment = null;
                throw;
            }
            if (disposed)
                return;
            core = view.CoreWebView2;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsWebMessageEnabled = mediaInput != null || ShortcutInput != null;
            if (core.Settings.IsWebMessageEnabled)
            {
                core.WebMessageReceived += delegate(object sender, CoreWebView2WebMessageReceivedEventArgs args)
                {
                    if (disposed || navigating || !IsAllowed(args.Source))
                        return;
                    var message = args.WebMessageAsJson;
                    int key;
                    string social;
                    if (mediaInput != null && WorkSocialState.TryInput(args, out social))
                        mediaInput(social);
                    else if (ShortcutInput != null && WebViewerInput.TryShortcut(message, out key))
                        ShortcutInput(key);
                    else if (mediaInput != null && message == "\"closeWorkSocial\"")
                        mediaInput("closeWorkSocial");
                };
            }
            await WebViewerInput.InstallAsync(core, playerKeys: ShortcutInput != null);
            if (disposed)
                return;
            if (suppressPlayback)
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    "if (top === window && location.origin === 'https://www.douyin.com') " +
                    "addEventListener('play', event => { if (event.target instanceof HTMLMediaElement) event.target.pause(); }, true);");
            if (disposed)
                return;
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted += OnNavigationCompleted;
            core.SourceChanged += delegate(object sender, CoreWebView2SourceChangedEventArgs args)
            {
                sourceRevision++;
                if (!disposed)
                {
                    Uri address;
                    Address = Uri.TryCreate(core.Source, UriKind.Absolute, out address) ? address : null;
                    if (pendingAddress == null && (!args.IsNewDocument || !navigating))
                        VerifySource();
                }
            };
            core.DOMContentLoaded += delegate(object sender, CoreWebView2DOMContentLoadedEventArgs args)
            {
                if (args.NavigationId == navigation)
                {
                    navigating = false;
                    VerifySource();
                }
            };
            core.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs args)
            {
                args.Handled = true;
                if (openOfficialLinks && args.IsUserInitiated && IsAllowed(args.Uri))
                {
                    string address = args.Uri;
                    view.Dispatcher.BeginInvoke(new Action(async () => await NavigateAsync(address)));
                }
            };
            if (!openOfficialLinks)
                core.LaunchingExternalUriScheme += (sender, args) => args.Cancel = true;
            core.PermissionRequested += delegate(object sender, CoreWebView2PermissionRequestedEventArgs args)
            {
                args.State = CoreWebView2PermissionState.Deny;
            };
            core.DownloadStarting += delegate(object sender, CoreWebView2DownloadStartingEventArgs args)
            {
                args.Cancel = true;
            };
            core.ProcessFailed += delegate(object sender, CoreWebView2ProcessFailedEventArgs args)
            {
                if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                    args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                    Error = "抖音页面已关闭，请重新打开。";
            };
        }

        internal static Task<CoreWebView2Environment> GetAccountEnvironmentAsync()
        {
            var path = PlatformWebProfiles.DouyinOverride;
            return string.IsNullOrWhiteSpace(path) ? BilibiliBrowser.GetEnvironmentAsync() : GetDedicatedEnvironmentAsync(path);
        }

        private static async Task<CoreWebView2Environment> GetDedicatedEnvironmentAsync(string path)
        {
            if (!WebViewRuntime.Current.State.CanUseWebView)
                throw new InvalidOperationException("WebView2 runtime unavailable.");
            if (dedicatedEnvironment == null)
            {
                path = Path.GetFullPath(path);
                Directory.CreateDirectory(path);
                dedicatedEnvironment = CreateDedicatedEnvironmentAsync(path);
            }
            var pending = dedicatedEnvironment;
            try { return await pending; }
            catch
            {
                if (dedicatedEnvironment == pending)
                    dedicatedEnvironment = null;
                throw;
            }
        }

        private static async Task<CoreWebView2Environment> CreateDedicatedEnvironmentAsync(string path)
        {
            var opened = await CoreWebView2Environment.CreateAsync(PlatformWebProfiles.BrowserExecutableFolder, path,
                new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
            opened.BrowserProcessExited += delegate
            {
                if (dedicatedEnvironment != null && dedicatedEnvironment.Status == TaskStatus.RanToCompletion &&
                    dedicatedEnvironment.Result == opened)
                    dedicatedEnvironment = null;
            };
            return opened;
        }

        private void OnViewLoaded(object sender, RoutedEventArgs args)
        {
            if (attached != null)
                attached.TrySetResult(true);
        }

        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (!openOfficialLinks && args.IsUserInitiated && pendingAddress == null)
            {
                args.Cancel = true;
                return;
            }
            if (pendingAddress != null)
            {
                if (args.IsRedirected || !string.Equals(pendingAddress, args.Uri, StringComparison.Ordinal))
                {
                    args.Cancel = true;
                    return;
                }
                pendingAddress = null;
            }
            if (!IsAllowed(args.Uri))
            {
                args.Cancel = true;
                if (!navigation.HasValue || args.NavigationId == navigation)
                {
                    Error = "抖音页面未能打开指定内容。";
                    core.IsMuted = true;
                    navigating = false;
                }
                return;
            }
            core.IsMuted = true;
            // A full reload can keep the same URL without a SourceChanged event.
            if (navigation != args.NavigationId)
                sourceRevision++;
            navigation = args.NavigationId;
            navigating = true;
            Error = null;
            StatusCode = 0;
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId != navigation)
                return;
            navigating = false;
            StatusCode = args.HttpStatusCode;
            if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled &&
                !(args.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted &&
                  args.HttpStatusCode >= 200 && args.HttpStatusCode < 300))
                Error = "抖音页面打开失败，请检查网络或重试。";
            else
                VerifySource();
        }

        private void VerifySource()
        {
            if (!IsAllowed(core.Source))
            {
                core.IsMuted = true;
                Error = "抖音页面已离开指定作品，请重新打开。";
            }
        }

        private bool IsAllowed(string address)
        {
            Uri uri;
            return Uri.TryCreate(address, UriKind.Absolute, out uri) && allowed(uri);
        }

        public void SetMuted(bool muted)
        {
            if (core != null && !disposed && (muted || !navigating))
            {
                try { core.IsMuted = muted; }
                catch (Exception error)
                {
                    if (!IsBrowserError(error))
                        throw;
                }
            }
        }

        public async Task<T> ReadAsync<T>(object request, object social = null) where T : class
        {
            if (disposed || navigating || Error != null || core == null)
                return null;
            var revision = generation;
            var page = navigation;
            var source = sourceRevision;
            try
            {
                if (!IsAllowed(core.Source))
                    return null;
                string pageScript = "(" + Script.Value + ")(" + json.Serialize(request);
                string script = social == null ? pageScript + ")" :
                    WorkSocialState.Script.Value + "(" + json.Serialize(social) + ",panel => " + pageScript + ",panel))";
                var result = await core.ExecuteScriptAsync(script);
                return !disposed && revision == generation && page == navigation && source == sourceRevision &&
                    !navigating && Error == null && IsAllowed(core.Source)
                    ? json.Deserialize<T>(result) : null;
            }
            catch (Exception error)
            {
                if (!IsBrowserError(error))
                    throw;
                return null;
            }
        }

        public async Task<bool> ScrollFeedAsync(DouyinChannel channel, int x, int y)
        {
            if (disposed || navigating || Error != null || core == null || x <= 0 || y <= 0)
                return false;
            try
            {
                Uri uri;
                if (!Uri.TryCreate(core.Source, UriKind.Absolute, out uri) || !DouyinWork.IsOfficial(uri, "www.douyin.com"))
                    return false;
                var query = HttpUtility.ParseQueryString(uri.Query);
                if (query["modal_id"] != null || !(channel == DouyinChannel.Following && uri.AbsolutePath == "/follow" ||
                    channel == DouyinChannel.Recommend && uri.AbsolutePath == "/" && query["recommend"] == "1"))
                    return false;
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", json.Serialize(new
                {
                    type = "mouseWheel", x, y, deltaX = 0, deltaY = 620
                }));
                return true;
            }
            catch (Exception error)
            {
                if (!IsBrowserError(error))
                    throw;
                return false;
            }
        }

        private static bool IsBrowserError(Exception error)
        {
            return error is COMException || error is InvalidOperationException || error is ArgumentException ||
                error is WebView2RuntimeNotFoundException;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (attached != null)
                attached.TrySetResult(false);
            view.Dispose();
        }
    }
}
