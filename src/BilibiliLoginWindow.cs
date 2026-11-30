using System;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal sealed class BilibiliLoginWindow
    {
        private const string LoginUrl = "https://passport.bilibili.com/pc/passport/login";
        private const string AccountUrl = "https://www.bilibili.com/";
        private const double LoginPageWidth = 1120;
        private readonly Window window;
        private readonly bool manageAccount;
        private readonly Grid surface;
        private readonly TextBlock status;
        private readonly Button retry;
        private readonly DispatcherTimer timeout;
        private WebView2CompositionControl view;
        private CoreWebView2 core;
        private ulong navigationId;
        private bool closed;

        internal static event Action AccountPageClosed;

        private BilibiliLoginWindow(Window owner, bool manageAccount)
        {
            this.manageAccount = manageAccount;
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("TwinPlay.BilibiliLoginWindow.xaml"))
                window = (Window)XamlReader.Load(xaml);
            if (manageAccount)
                window.Title = "B 站账号";
            window.Owner = owner;
            window.Resources.MergedDictionaries.Add(owner.Resources);
            window.SourceInitialized += delegate
            {
                WindowController.UseDarkTitleBar(new WindowInteropHelper(window).Handle);
            };

            surface = (Grid)window.FindName("BilibiliLoginSurface");
            status = (TextBlock)window.FindName("BilibiliLoginStatus");
            retry = (Button)window.FindName("RetryBilibiliLogin");
            timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
            timeout.Tick += delegate { ShowFailure("B 站官方页面加载超时。请检查网络后重试。"); };
            retry.Click += OpenPage;
            window.Loaded += OpenPage;
            window.Closed += delegate
            {
                closed = true;
                timeout.Stop();
                CloseView();
            };
        }

        public static void Show(Window owner, bool manageAccount = false)
        {
            new BilibiliLoginWindow(owner, manageAccount).window.ShowDialog();
            var closed = AccountPageClosed;
            if (closed != null)
                closed();
        }

        private async void OpenPage(object sender, RoutedEventArgs args)
        {
            if (closed || !retry.IsEnabled)
                return;
            retry.IsEnabled = false;
            CloseView();
            if (closed)
                return;

            status.Text = manageAccount ? "正在打开 B 站官方页面…" : "正在打开 B 站官方登录页面…";
            timeout.Start();
            WebView2CompositionControl opened = null;
            CoreWebView2Environment environment = null;
            try
            {
                opened = new WebView2CompositionControl { Focusable = true };
                view = opened;
                AutomationProperties.SetName(opened, manageAccount ? "B 站官方页面" : "B 站官方登录页面");
                opened.SizeChanged += delegate
                {
                    if (opened == view && opened.ActualWidth > 0)
                        opened.ZoomFactor = Math.Min(1, opened.ActualWidth / LoginPageWidth);
                };
                surface.Children.Add(opened);
                environment = await BilibiliBrowser.GetEnvironmentAsync();
                if (opened != view)
                    return;
                await opened.EnsureCoreWebView2Async(environment);
                if (opened != view)
                    return;

                core = opened.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.IsMuted = true;
                core.NavigationStarting += OnNavigationStarting;
                core.NavigationCompleted += OnNavigationCompleted;
                core.NewWindowRequested += OnNewWindowRequested;
                core.PermissionRequested += delegate(object source, CoreWebView2PermissionRequestedEventArgs permission)
                {
                    permission.State = CoreWebView2PermissionState.Deny;
                };
                core.DownloadStarting += delegate(object source, CoreWebView2DownloadStartingEventArgs download)
                {
                    download.Cancel = true;
                };
                core.ProcessFailed += OnProcessFailed;
                core.Navigate(manageAccount ? AccountUrl : LoginUrl);
            }
            catch (Exception error)
            {
                if (closed || opened != view)
                    return;
                if (core == null)
                    BilibiliBrowser.DiscardEnvironment(environment);
                RoomLog.Write("BILI_LOGIN_WEBVIEW_FAILED " + error.GetType().Name + " code=" + error.HResult);
                ShowFailure(error is WebView2RuntimeNotFoundException
                    ? "需要安装 Microsoft Edge WebView2 Runtime。安装后可在此重试。"
                    : "无法启动 B 站登录页面。请检查 WebView2 Runtime 是否可用，以及 TwinPlay 网页资料目录是否可写。");
            }
        }

        private static bool IsOfficialPage(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps &&
                uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
                (uri.Host == "passport.bilibili.com" || uri.Host == "account.bilibili.com" || uri.Host == "www.bilibili.com");
        }

        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (sender != core || !IsOfficialPage(args.Uri))
            {
                args.Cancel = true;
                return;
            }
            navigationId = args.NavigationId;
            timeout.Start();
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (sender != core || args.NavigationId != navigationId)
                return;
            if (!args.IsSuccess || args.HttpStatusCode >= 400)
            {
                if (args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled)
                    return;
                RoomLog.Write("BILI_LOGIN_NAVIGATION_FAILED " + args.WebErrorStatus + " http=" + args.HttpStatusCode);
                ReportPageFailure("B 站官方页面加载失败。请检查网络后重试。");
                return;
            }

            timeout.Stop();
            status.Text = manageAccount
                ? "可在 B 站官方页面的头像菜单切换账号或退出，完成后点击「返回」。"
                : "请在 B 站官方页面登录，完成后点击「返回」。";
            retry.Content = "重新加载";
            retry.IsEnabled = true;
        }

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs args)
        {
            args.Handled = true;
            var url = args.Uri;
            if (sender == core && args.IsUserInitiated && IsOfficialPage(url))
            {
                var browser = core;
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (browser == core)
                        browser.Navigate(url);
                }));
            }
        }

        private void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs args)
        {
            if (sender == core && (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited))
                ReportPageFailure("B 站官方页面已关闭，可以重试。");
        }

        private void ReportPageFailure(string message)
        {
            // Retire the controller after the WebView2 event returns.
            var failed = core;
            var failedNavigation = navigationId;
            window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (failed == core && failedNavigation == navigationId)
                    ShowFailure(message);
            }));
        }

        private void ShowFailure(string message)
        {
            timeout.Stop();
            CloseView();
            if (closed)
                return;
            status.Text = message;
            retry.Content = "重试";
            retry.IsEnabled = true;
        }

        private void CloseView()
        {
            var closing = view;
            view = null;
            core = null;
            if (closing != null)
            {
                surface.Children.Remove(closing);
                closing.Dispose();
            }
        }
    }
}
