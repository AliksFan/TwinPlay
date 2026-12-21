using System;
using System.Windows;
using System.Windows.Controls;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private bool waitingForWebView;
        private bool measureRecoveredWebFrame;
        public event Action InstallWebViewRequested;

        private void AttachMediaWebViewAction()
        {
            Find<Button>("MediaWebViewAction").Click += delegate
            {
                if (WebViewRuntime.Current.State.CanUseWebView)
                    ResumeWebPlayback();
                else if (InstallWebViewRequested != null)
                    InstallWebViewRequested();
            };
        }

        private void ResumeWebPlayback()
        {
            if (!waitingForWebView || holdingForSolo || state == null)
                return;
            recoveryWork = PlaybackHealthKey.From(state);
            recoveringEnd = true;
            BeginPlaybackAlignment();
            RoomLog.Write("PLAYER_WEBVIEW_RESUME_LOCAL " + state);
            if (IsShortVideo)
                ReopenCurrentShort(localRetry: true);
            else if (source != null && source.IsWeb)
            {
                OpenWeb(source);
                measureRecoveredWebFrame = web != null;
            }
        }

        public void UpdateWebViewRuntime(WebViewRuntimeState runtime, bool resumeCurrent)
        {
            if (resumeCurrent && waitingForWebView)
                ResumeWebPlayback();
            else if (waitingForWebView)
                ShowWebViewAction(runtime);
            else
                RefreshShortRoomPrompt();
        }

        private void BlockWebPlayback()
        {
            waitingForWebView = true;
            ShowWebViewAction(WebViewRuntime.Current.State);
            UpdateControls();
            if (!IsShortVideo && StartupCinemaSettled != null)
                StartupCinemaSettled("webview-unavailable");
        }

        private void ShowWebViewAction(WebViewRuntimeState runtime)
        {
            string status = WindowController.WebViewInstallStatus(runtime);
            ShowMessage(runtime.CanUseWebView ? "WebView2 已就绪。" :
                status ?? "此视频需要 WebView2。");
            var button = Find<Button>("MediaWebViewAction");
            button.Content = runtime.CanUseWebView ? "打开当前视频" :
                WindowController.WebViewInstallButton(runtime, "安装 WebView2");
            button.IsEnabled = runtime.InstallState != WebViewRuntimeInstallState.Installing;
            button.Visibility = Visibility.Visible;
        }
    }
}
