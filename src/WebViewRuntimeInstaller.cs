using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace TwinPlay
{
    internal static class WebViewRuntimeInstaller
    {
        private const string BootstrapperName = "MicrosoftEdgeWebview2Setup.exe";
        private static readonly Uri Bootstrapper = new Uri("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
        private const int DownloadLimit = 8 * 1024 * 1024;

        internal static Task<string> InstallAndVerifyAsync()
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TwinPlay", "WebView2Install");
            return InstallAndVerifyAsync(root, WebViewRuntimeProbe.SystemVersion, DownloadAndRun,
                dataDirectory => WebViewRuntimeProbe.VerifyEnvironmentAsync(null, dataDirectory));
        }

        internal static async Task<string> InstallAndVerifyAsync(string root, Func<string> systemVersion,
            Action<string> install, Func<string, Task<string>> verify)
        {
            Directory.CreateDirectory(root);
            using (await AcquireInstallLockAsync(root).ConfigureAwait(false))
            {
                var attempt = Path.Combine(root, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(attempt);
                try
                {
                    // Another TwinPlay process or Windows Update may have installed it already.
                    if (systemVersion() == null)
                        install(Path.Combine(attempt, BootstrapperName));

                    // Registration can appear shortly after the bootstrapper exits.
                    for (int retry = 0; retry < 10; retry++)
                    {
                        if (systemVersion() != null)
                        {
                            var version = await verify(Path.Combine(attempt, "ProbeProfile")).ConfigureAwait(false);
                            if (version != null && version == systemVersion())
                                return version;
                            break;
                        }
                        await Task.Delay(500).ConfigureAwait(false);
                    }
                    throw new WebViewRuntimeInstallException("安装结束后未检测到可用的系统 WebView2，请重试。");
                }
                finally { CleanAttempt(attempt); }
            }
        }

        private static void DownloadAndRun(string setup)
        {
            try { DownloadBootstrapper(setup); }
            catch (WebException)
            {
                throw new WebViewRuntimeInstallException("无法从微软下载 WebView2 安装程序，请检查网络后重试。");
            }
            using (var file = File.Open(setup, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                VerifyBootstrapper(file);
                RunBootstrapper(setup);
            }
        }

        private static async Task<FileStream> AcquireInstallLockAsync(string root)
        {
            var path = Path.Combine(root, "install.lock");
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException error)
                {
                    int win32 = error.HResult & 0xffff;
                    if (win32 != 32 && win32 != 33)
                        throw;
                    if (elapsed.Elapsed > TimeSpan.FromMinutes(10))
                        throw new WebViewRuntimeInstallException("另一个 TwinPlay 正在安装 WebView2，请稍后重试。");
                }
                await Task.Delay(500).ConfigureAwait(false);
            }
        }

        private static void CleanAttempt(string attempt)
        {
            // The hidden browser process can still be releasing its scratch files.
            for (int retry = 0; retry < 8; retry++)
            {
                try
                {
                    Directory.Delete(attempt, true);
                    return;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Thread.Sleep(250);
            }
            RoomLog.Write("WEBVIEW2_INSTALL_SCRATCH_CLEANUP_PENDING");
        }

        internal static void DownloadBootstrapper(string path)
        {
            // This app is compiled with the Framework compiler, which can
            // default HttpWebRequest to the older CLR TLS compatibility mode.
            var protocols = ServicePointManager.SecurityProtocol;
            if (protocols != 0 && (protocols & SecurityProtocolType.Tls12) == 0)
                ServicePointManager.SecurityProtocol = protocols | SecurityProtocolType.Tls12;
            var uri = Bootstrapper;
            var deadline = Stopwatch.StartNew();
            for (int redirect = 0; redirect <= 5; redirect++)
            {
                var request = (HttpWebRequest)WebRequest.Create(uri);
                request.AllowAutoRedirect = false;
                request.Timeout = 20000;
                request.ReadWriteTimeout = 20000;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    switch ((int)response.StatusCode)
                    {
                        case 301:
                        case 302:
                        case 303:
                        case 307:
                        case 308:
                            Uri next;
                            if (!Uri.TryCreate(uri, response.Headers[HttpResponseHeader.Location], out next) ||
                                !IsDownloadUri(next))
                                throw new WebViewRuntimeInstallException("微软安装程序的下载地址校验失败。");
                            uri = next;
                            continue;
                        case 200:
                            if (IsDownloadUri(uri) && response.ContentLength <= DownloadLimit)
                            {
                                SaveBootstrapper(response, path, deadline);
                                return;
                            }
                            break;
                    }
                    break;
                }
            }
            throw new WebViewRuntimeInstallException("无法确认微软 WebView2 安装程序的下载来源。");
        }

        internal static bool IsDownloadUri(Uri uri)
        {
            return uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
                uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
                uri.DnsSafeHost.EndsWith(".dl.delivery.mp.microsoft.com", StringComparison.OrdinalIgnoreCase) &&
                uri.AbsolutePath.StartsWith("/filestreamingservice/files/", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(uri.AbsolutePath), BootstrapperName, StringComparison.OrdinalIgnoreCase);
        }

        private static void SaveBootstrapper(HttpWebResponse response, string path, Stopwatch deadline)
        {
            using (var source = response.GetResponseStream())
            using (var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[32768];
                int count;
                while ((count = source.Read(buffer, 0, buffer.Length)) != 0)
                {
                    if (file.Length + count > DownloadLimit || deadline.Elapsed > TimeSpan.FromMinutes(2))
                        throw new WebViewRuntimeInstallException("微软 WebView2 安装程序下载未完成，请重试。");
                    file.Write(buffer, 0, count);
                }
                if (file.Length == 0 || (response.ContentLength >= 0 && response.ContentLength != file.Length))
                    throw new WebViewRuntimeInstallException("微软 WebView2 安装程序下载不完整，请重试。");
            }
        }

        internal static void VerifyBootstrapper(FileStream file)
        {
            if (!AuthenticodePublisher.IsMicrosoft(file))
                throw new WebViewRuntimeInstallException("WebView2 安装程序的微软数字签名校验失败。");
            RoomLog.Write("WEBVIEW2_INSTALL_BOOTSTRAPPER_PUBLISHER_VERIFIED");
        }

        private static void RunBootstrapper(string path)
        {
            int exit;
            try
            {
                // Microsoft's bootstrapper chooses per-user or per-machine installation itself.
                using (var process = Process.Start(new ProcessStartInfo(path, "/silent /install")
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(path)
                }))
                {
                    if (process == null)
                        throw new WebViewRuntimeInstallException("无法启动微软 WebView2 安装程序，请重试。");
                    process.WaitForExit();
                    exit = process.ExitCode;
                }
            }
            catch (Win32Exception error)
            {
                if (error.NativeErrorCode == 1223)
                    throw new OperationCanceledException();
                throw;
            }

            RoomLog.Write("WEBVIEW2_INSTALL_BOOTSTRAPPER_EXIT code=" + exit.ToString("X8"));
            if (exit == 1223 || exit == 1602 || exit == unchecked((int)0x800704C7) ||
                exit == unchecked((int)0x80070642))
                throw new OperationCanceledException();
            if (exit != 0)
                throw new WebViewRuntimeInstallException("微软 WebView2 安装程序安装失败，请重试。");
        }
    }
}
