using System;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private readonly IWebViewRuntimeService webViewRuntime;
        private WebViewRuntimeState displayedRuntime;
        private bool webViewNoticeRequested;
        private long runtimePlaybackScope;
        private long? runtimeInstallScope;

        private void AttachWebViewRuntime()
        {
            var subscription = webViewRuntime.Subscribe(window.Dispatcher, _ => RefreshWebViewRuntime());
            displayedRuntime = webViewRuntime.State;
            player.InstallWebViewRequested += StartWebViewInstall;
            Get<Button>("InstallWebView").Click += delegate { StartWebViewInstall(); };
            Get<Button>("DeferWebView").Click += delegate
            {
                webViewNoticeRequested = false;
                UpdateWebViewNotice(webViewRuntime.State);
            };
            window.Loaded += delegate
            {
                if (!webViewRuntime.State.HasSystemRuntime && RecordFirstWebViewNotice())
                    webViewNoticeRequested = true;
                RefreshWebViewRuntime();
            };
            window.Closed += delegate { subscription.Dispose(); };
        }

        private static bool RecordFirstWebViewNotice()
        {
            var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(local))
                local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var directory = Path.Combine(local, "TwinPlay");
            var marker = Path.Combine(directory, "webview2-intro-seen");
            try
            {
                Directory.CreateDirectory(directory);
                using (File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
                return true;
            }
            catch (IOException)
            {
                if (File.Exists(marker))
                    return false;
                RoomLog.Write("WEBVIEW_INTRO_PERSIST_FAILED IOException");
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                RoomLog.Write("WEBVIEW_INTRO_PERSIST_FAILED UnauthorizedAccessException");
                return true;
            }
        }

        private bool RequireWebView()
        {
            var runtime = webViewRuntime.State;
            if (runtime.CanUseWebView)
                return true;
            webViewNoticeRequested = true;
            UpdateWebViewNotice(runtime);
            return false;
        }

        private async void StartWebViewInstall()
        {
            var runtime = webViewRuntime.State;
            if (closing || runtime.HasSystemRuntime || runtime.InstallState == WebViewRuntimeInstallState.Installing)
                return;
            runtimeInstallScope = runtimePlaybackScope;
            var result = webViewRuntime.InstallAsync();
            RefreshWebViewRuntime();
            await result;
            RefreshWebViewRuntime();
        }

        private void RefreshWebViewRuntime()
        {
            if (closing)
                return;
            var runtime = webViewRuntime.State;
            UpdateWebViewNotice(runtime);
            if (ReferenceEquals(displayedRuntime, runtime))
                return;
            bool becameAvailable = !displayedRuntime.CanUseWebView && runtime.CanUseWebView;
            // The player owns the current work and clock. This only fences room changes during installation.
            bool resumeCurrent = becameAvailable && runtimeInstallScope == runtimePlaybackScope && cleanup == null;
            displayedRuntime = runtime;
            player.UpdateWebViewRuntime(runtime, resumeCurrent);
            UpdatePlatformAccountRows(bilibiliAccount.Status, douyinAccount.Status);
            if (becameAvailable)
            {
                SyncShortPreloads();
                ConsiderStartupShortPreload();
            }
        }

        private void UpdateWebViewNotice(WebViewRuntimeState runtime)
        {
            var notice = Get<Border>("WebViewNotice");
            if (!webViewNoticeRequested || runtime.HasSystemRuntime)
            {
                notice.Visibility = Visibility.Collapsed;
                return;
            }
            var label = Get<TextBlock>("WebViewNoticeText");
            string message = runtime.CanUseWebView
                ? "可使用旧版 WebView2 观看网页视频。也可以安装系统版。"
                : "安装 WebView2 后即可观看 B 站和抖音。你仍可播放本地视频和使用房间。";
            var status = WebViewInstallStatus(runtime);
            if (status != null)
                message += "\n" + status;
            var install = Get<Button>("InstallWebView");
            install.Content = WebViewInstallButton(runtime, "立即安装");
            install.IsEnabled = runtime.InstallState != WebViewRuntimeInstallState.Installing;
            notice.Visibility = Visibility.Visible;
            if (label.Text != message)
            {
                label.Text = message;
                RaiseFeedbackEvent(label, message);
            }
        }

        internal static string WebViewInstallStatus(WebViewRuntimeState runtime)
        {
            switch (runtime.InstallState)
            {
                case WebViewRuntimeInstallState.Installing: return "正在安装 WebView2…";
                case WebViewRuntimeInstallState.Cancelled: return runtime.Error ?? "已取消 WebView2 安装。";
                case WebViewRuntimeInstallState.Failed: return runtime.Error ?? "WebView2 安装失败，请重试。";
                default: return null;
            }
        }

        internal static string WebViewInstallButton(WebViewRuntimeState runtime, string initial)
        {
            switch (runtime.InstallState)
            {
                case WebViewRuntimeInstallState.Installing: return "正在安装…";
                case WebViewRuntimeInstallState.Cancelled:
                case WebViewRuntimeInstallState.Failed: return "重试安装";
                default: return initial;
            }
        }
    }
}
