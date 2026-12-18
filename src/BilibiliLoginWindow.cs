using System;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal sealed class PlatformLoginWindow
    {
        private const string BilibiliLoginUrl = "https://passport.bilibili.com/pc/passport/login";
        private readonly bool bilibili;
        private readonly string platform, candidate;
        private readonly Window window;
        private readonly Grid surface;
        private readonly TextBlock status;
        private readonly Button retry;
        private readonly Action<int> playerShortcut;
        private WebView2 view;
        private CoreWebView2 core;
        private CoreWebView2Profile profile;
        private BilibiliAccountProbe biliProbe;
        private TaskCompletionSource<bool> navigation;
        private ulong navigationId;
        private PlatformAccountStatus confirmed;
        private bool closed;

        private PlatformLoginWindow(Window owner, bool bilibili, Action<int> shortcut)
        {
            this.bilibili = bilibili;
            playerShortcut = shortcut;
            platform = bilibili ? "B 站" : "抖音";
            candidate = PlatformWebProfiles.NewProfile(bilibili);
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("TwinPlay.BilibiliLoginWindow.xaml"))
                window = (Window)XamlReader.Load(xaml);
            window.Title = "登录 " + platform;
            window.Owner = owner;
            window.Resources.MergedDictionaries.Add(owner.Resources);
            surface = (Grid)window.FindName("BilibiliLoginSurface");
            status = (TextBlock)window.FindName("BilibiliLoginStatus");
            retry = (Button)window.FindName("RetryBilibiliLogin");
            var cancel = (Button)window.FindName("ReturnFromBilibiliLogin");
            cancel.Content = "取消";
            cancel.Click += delegate { if (!closed) window.Close(); };
            if (!bilibili)
            {
                AutomationProperties.SetAutomationId(window, "DouyinAccountWindow");
                AutomationProperties.SetAutomationId(status, "DouyinAccountPageStatus");
                AutomationProperties.SetAutomationId(cancel, "CloseDouyinAccountPage");
                AutomationProperties.SetAutomationId(retry, "RetryDouyinLogin");
            }
            window.SourceInitialized += delegate
            {
                WindowController.UseDarkTitleBar(new WindowInteropHelper(window).Handle);
            };
            retry.Click += OpenPage;
            window.Loaded += OpenPage;
            window.Closed += delegate
            {
                closed = true;
                if (confirmed == null)
                    PlatformWebProfiles.Delete(profile);
                CloseView();
            };
        }

        public static PlatformAccountStatus Show(Window owner, bool bilibili, Action<int> playerShortcut)
        {
            var login = new PlatformLoginWindow(owner, bilibili, playerShortcut);
            login.window.ShowDialog();
            return login.confirmed;
        }

        private async void OpenPage(object sender, RoutedEventArgs args)
        {
            if (closed || !retry.IsEnabled)
                return;
            retry.IsEnabled = false;
            CloseView();
            status.Text = "正在打开 " + platform + " 官方登录页面…";
            var opened = new WebView2 { Focusable = true };
            view = opened;
            WebViewerInput.EnableIme(opened);
            AutomationProperties.SetName(opened, platform + "官方登录页面");
            if (bilibili)
                opened.SizeChanged += delegate
                {
                    if (opened == view && opened.ActualWidth > 0)
                        opened.ZoomFactor = Math.Min(1, opened.ActualWidth / 1120);
                };
            surface.Children.Add(opened);
            try
            {
                var loading = OpenViewAsync(opened);
                var timeout = Task.Delay(TimeSpan.FromSeconds(25));
                if (await Task.WhenAny(loading, timeout) != loading)
                {
                    if (opened == view)
                        ShowFailure("官方登录页面加载超时。请检查网络后重试。", resetView: true);
                    return;
                }
                bool ready = await loading;
                if (opened != view)
                    return;
                if (!ready)
                {
                    ShowFailure("官方登录页面加载失败。请检查网络后重试。");
                    return;
                }
                status.Text = bilibili ? "请在官方页面完成登录。TwinPlay 核实身份后将自动返回。" :
                    "请点抖音页面右上角的「登录」。TwinPlay 核实身份后将自动返回。";
                await VerifyAsync(opened);
            }
            catch (Exception error)
            {
                if (opened != view)
                    return;
                RoomLog.Write("PLATFORM_LOGIN_FAILED " + platform + " " + error.GetType().Name);
                ShowFailure(error is WebView2RuntimeNotFoundException
                    ? "请安装 Microsoft Edge WebView2 Runtime 后重试。"
                    : "无法确认登录。请检查网络和 TwinPlay 网页资料目录后重试。");
            }
        }

        private async Task<bool> OpenViewAsync(WebView2 opened)
        {
            var environment = await (bilibili ? BilibiliBrowser.GetEnvironmentAsync() : DouyinWebView.GetAccountEnvironmentAsync());
            if (opened != view)
                return false;
            await opened.EnsureCoreWebView2Async(environment, PlatformWebProfiles.Options(environment, candidate));
            if (opened != view)
                return false;
            var browser = core = opened.CoreWebView2;
            profile = browser.Profile;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.IsMuted = true;
            browser.NavigationStarting += (source, request) =>
            {
                request.Cancel = browser != core || !IsOfficialPage(request.Uri);
                if (!request.Cancel)
                    navigationId = request.NavigationId;
            };
            browser.NavigationCompleted += (source, result) =>
            {
                if (browser != core || result.NavigationId != navigationId)
                    return;
                bool ready = result.HttpStatusCode < 400 &&
                    (result.IsSuccess || (result.HttpStatusCode >= 200 && result.HttpStatusCode < 300 &&
                        result.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted));
                navigation.TrySetResult(ready);
                if (!ready && result.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    ShowFailure("官方登录页面加载失败。请检查网络后重试。");
            };
            browser.NewWindowRequested += (source, request) =>
            {
                request.Handled = true;
                string url = request.Uri;
                if (request.IsUserInitiated && IsOfficialPage(url))
                    window.Dispatcher.BeginInvoke(new Action(() => { if (core == browser) browser.Navigate(url); }));
            };
            browser.PermissionRequested += (source, request) => { request.State = CoreWebView2PermissionState.Deny; };
            browser.DownloadStarting += (source, request) => { request.Cancel = true; };
            browser.ProcessFailed += (source, failure) =>
            {
                if (browser == core && (failure.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                    failure.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited))
                {
                    navigation.TrySetResult(false);
                    ShowFailure("官方登录页面已关闭。请重试。");
                }
            };
            if (!bilibili)
                await browser.AddScriptToExecuteOnDocumentCreatedAsync(
                    "if (top === window && location.origin === 'https://www.douyin.com') " +
                    "addEventListener('play', event => { if (event.target instanceof HTMLMediaElement) event.target.pause(); }, true);");
            if (opened != view)
                return false;
            browser.WebMessageReceived += (source, message) =>
            {
                int key;
                if (browser == core && IsOfficialPage(message.Source) &&
                    WebViewerInput.TryShortcut(message.WebMessageAsJson, out key))
                    WebViewerInput.DispatchOwnedShortcut(window, key, playerShortcut);
            };
            await WebViewerInput.InstallAsync(browser, playerKeys: true);
            if (opened != view)
                return false;
            var resultTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            navigation = resultTask;
            browser.Navigate(bilibili ? BilibiliLoginUrl : DouyinAccount.AccountPage);
            return await resultTask.Task;
        }

        private async Task VerifyAsync(WebView2 opened)
        {
            var deadline = DateTime.UtcNow.AddMinutes(2);
            if (bilibili)
                biliProbe = new BilibiliAccountProbe(surface, candidate);
            while (opened == view && !retry.IsEnabled && DateTime.UtcNow < deadline)
            {
                var account = bilibili ? await biliProbe.ReadAsync() :
                    await DouyinAccount.ProbeAsync(surface, candidate, () => opened != view || retry.IsEnabled);
                if (opened != view || retry.IsEnabled)
                    return;
                if (account.HasConfirmedIdentity)
                {
                    PlatformWebProfiles.Select(bilibili, candidate);
                    confirmed = account;
                    window.Close();
                    return;
                }
                await Task.Delay(2500);
            }
            if (opened == view && !retry.IsEnabled)
                ShowFailure("登录身份尚未确认。扫码过期或网络恢复后可重试。");
        }

        private bool IsOfficialPage(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return false;
            if (!bilibili)
                return DouyinAccount.IsAccountHost(uri);
            return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
                (uri.Host == "passport.bilibili.com" || uri.Host == "account.bilibili.com" || uri.Host == "www.bilibili.com");
        }

        private void ShowFailure(string message, bool resetView = false)
        {
            if (resetView)
                CloseView();
            status.Text = platform + " · " + message;
            retry.IsEnabled = true;
        }

        private void CloseView()
        {
            var closing = view;
            view = null;
            core = null;
            if (navigation != null)
                navigation.TrySetResult(false);
            if (biliProbe != null)
            {
                biliProbe.Dispose();
                biliProbe = null;
            }
            if (closing != null)
            {
                surface.Children.Remove(closing);
                closing.Dispose();
            }
        }
    }
}
