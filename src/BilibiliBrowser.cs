using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal sealed class BilibiliBrowser : IDisposable
    {
        private static Task<CoreWebView2Environment> environment;
        private static readonly Lazy<string> Script = new Lazy<string>(() =>
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("TwinPlay.BilibiliPlayer.js")))
                return reader.ReadToEnd();
        });
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly bool alignmentOnly;
        private readonly bool watchInput;
        private readonly bool shortVideo;
        private readonly IWebView2 control;
        private CoreWebView2 core;
        private Task initialization;
        private TaskCompletionSource<bool> attached;
        private string startingStage;
        private bool disposed;
        private bool navigating;
        private ulong? currentNavigation;
        private int generation;
        private EpisodeSource source;
        public readonly FrameworkElement View;
        public string Error { get; private set; }
        public bool NavigationFailed { get; private set; }
        public bool Settings { get; private set; }
        public string RuntimeVersion { get; private set; }
        public ulong NavigationStamp { get { return !disposed && !navigating && Error == null ? currentNavigation.GetValueOrDefault() : 0; } }
        public event Action<string> MediaInput;
        public event Action<int> ShortcutInput;

        public BilibiliBrowser(bool alignmentOnly = false, bool watchInput = false, bool shortVideo = false)
        {
            this.alignmentOnly = alignmentOnly;
            this.watchInput = watchInput;
            this.shortVideo = shortVideo;
            // The capture-backed presenter can lose part of the visible frame under desktop composition.
            // The alignment browser still needs a WPF visual so it can decode without appearing in the room.
            control = alignmentOnly ? (IWebView2)new WebView2CompositionControl() : new WebView2();
            View = (FrameworkElement)control;
            View.Focusable = watchInput;
            View.IsHitTestVisible = watchInput;
            if (!alignmentOnly)
            {
                control.DefaultBackgroundColor = System.Drawing.Color.FromArgb(8, 9, 10);
                View.IsEnabled = watchInput;
            }
            View.SizeChanged += delegate { UpdateZoom(); };
            AutomationProperties.SetName(View, "B 站官方页面");
        }

        internal static async Task<CoreWebView2Environment> GetEnvironmentAsync()
        {
            var pending = environment;
            if (pending == null)
            {
                var overridePath = Environment.GetEnvironmentVariable("TWINPLAY_WEBVIEW_DATA");
                var profile = string.IsNullOrWhiteSpace(overridePath)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinPlay", "WebView2")
                    : Path.GetFullPath(overridePath);
                Directory.CreateDirectory(profile);
                environment = pending = CoreWebView2Environment.CreateAsync(null, profile,
                    new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
            }
            try { return await pending; }
            catch
            {
                if (environment == pending)
                    environment = null;
                throw;
            }
        }

        internal static void DiscardEnvironment(CoreWebView2Environment failed)
        {
            if (failed != null && environment != null && environment.Status == TaskStatus.RanToCompletion &&
                environment.Result == failed)
                environment = null;
        }

        public async Task OpenAsync(EpisodeSource requested)
        {
            if (disposed)
                return;
            var revision = ++generation;
            source = requested;
            Error = null;
            NavigationFailed = false;
            navigating = true;
            currentNavigation = null;
            try
            {
                if (initialization == null)
                    initialization = InitializeAsync();
                await initialization;
                if (!disposed && revision == generation)
                {
                    startingStage = "navigate";
                    core.IsMuted = true;
                    core.Navigate(requested.Url);
                }
            }
            catch (Exception error)
            {
                if (disposed || revision != generation)
                    return;
                RoomLog.Write("BILI_WEBVIEW_START_FAILED " + error.GetType().Name + " code=" + error.HResult +
                    " stage=" + startingStage);
                Error = error is WebView2RuntimeNotFoundException
                    ? "请安装 Microsoft Edge WebView2 Runtime 后重新打开 B 站视频。"
                    : "无法打开 B 站页面。请检查 WebView2 Runtime 和浏览资料目录后重试。";
            }
        }

        private async Task InitializeAsync()
        {
            if (!View.IsLoaded)
            {
                attached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                View.Loaded += OnViewLoaded;
                await attached.Task;
                View.Loaded -= OnViewLoaded;
                attached = null;
            }
            if (disposed)
                return;
            startingStage = "environment";
            var env = await GetEnvironmentAsync();
            if (disposed)
                return;
            startingStage = "controller";
            await control.EnsureCoreWebView2Async(env);
            if (disposed)
                return;
            core = control.CoreWebView2;
            startingStage = "bridge";
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsWebMessageEnabled = watchInput;
            if (watchInput)
                core.WebMessageReceived += OnWebMessage;
            core.Settings.IsStatusBarEnabled = false;
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted += OnNavigationCompleted;
            core.DOMContentLoaded += delegate(object sender, CoreWebView2DOMContentLoadedEventArgs args)
            {
                if (args.NavigationId == currentNavigation)
                    navigating = false;
            };
            core.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs args)
            {
                args.Handled = true;
            };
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
                    Error = "B 站页面已关闭，请重新打开视频。";
            };
            await core.AddScriptToExecuteOnDocumentCreatedAsync(alignmentOnly
                ? "(function (alignmentOnly) {\n" + Script.Value + "\n})(true);"
                : Script.Value);
            if (!disposed)
                RuntimeVersion = env.BrowserVersionString;
        }

        private void OnViewLoaded(object sender, RoutedEventArgs args)
        {
            if (attached != null)
                attached.TrySetResult(true);
        }

        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (disposed || source == null || !source.MatchesUrl(args.Uri))
            {
                args.Cancel = true;
                return;
            }
            currentNavigation = args.NavigationId;
            navigating = true;
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId != currentNavigation)
                return;
            navigating = false;
            if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            {
                RoomLog.Write("BILI_NAVIGATION_FAILED " + args.WebErrorStatus + " http=" + args.HttpStatusCode);
                NavigationFailed = true;
                Error = "B 站页面打开失败。请检查网络或重试。";
            }
        }

        public void SetSettings(bool open)
        {
            if (alignmentOnly || Settings == open)
                return;
            Settings = open;
            View.IsHitTestVisible = View.Focusable = open || watchInput;
            View.IsEnabled = open || watchInput;
            UpdateZoom();
            if (open)
                View.Focus();
            else
                System.Windows.Input.Keyboard.ClearFocus();
        }

        private void UpdateZoom()
        {
            if (Settings)
                control.ZoomFactor = Math.Max(0.45, Math.Min(1, View.ActualWidth / 1390));
            else
                control.ZoomFactor = 1;
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (disposed || navigating || Settings || source == null || !source.MatchesUrl(args.Source))
                return;
            var message = args.WebMessageAsJson;
            const string keyPrefix = "\"shortcut:";
            if (message.StartsWith(keyPrefix, StringComparison.Ordinal) && message.EndsWith("\"", StringComparison.Ordinal))
            {
                int virtualKey;
                if (int.TryParse(message.Substring(keyPrefix.Length, message.Length - keyPrefix.Length - 1),
                    NumberStyles.None, CultureInfo.InvariantCulture, out virtualKey) && virtualKey > 0 && virtualKey < 255 && ShortcutInput != null)
                    ShortcutInput(virtualKey);
                return;
            }
            switch (message)
            {
                case "\"fullscreenToggle\"":
                case "\"fullscreenExit\"":
                case "\"pointerMove\"":
                case "\"videoClick\"":
                case "\"closeWorkSocial\"":
                    if (MediaInput != null)
                        MediaInput(message.Substring(1, message.Length - 2));
                    break;
            }
        }

        public void SetMuted(bool muted)
        {
            if (alignmentOnly)
                muted = true;
            if (core != null && !disposed && core.IsMuted != muted)
                core.IsMuted = muted;
        }

        public async Task<BilibiliSample> StepAsync(double position, bool play, long serial, bool includeParts,
            double rate = 1, double volume = 1, bool muted = false, string subtitle = "", bool hold = false,
            bool danmakuOptions = false, int? quality = null, long qualityRequest = 0, bool warm = false,
            bool measurePresentation = true)
        {
            if (alignmentOnly || disposed || navigating || core == null || Error != null)
                return null;
            var revision = generation;
            var navigation = currentNavigation;
            var requested = source;
            if (!requested.MatchesUrl(core.Source))
                return new BilibiliSample { Mismatch = true };
            var command = json.Serialize(new
            {
                bvid = requested.Bvid, part = requested.Part, cid = CommandId(requested.Cid),
                episodeId = CommandId(requested.EpisodeId), seasonId = CommandId(requested.SeasonId),
                position, play, serial, pages = includeParts, settings = Settings, roomWatch = watchInput, shortVideo,
                rate, volume, muted, subtitle, hold, danmakuOptions, quality, qualityRequest, warm, measurePresentation
            });
            try
            {
                var response = await core.ExecuteScriptAsync("window.__twinPlayStep && window.__twinPlayStep(" + command + ")");
                if (!disposed && revision == generation && navigation == currentNavigation && !navigating &&
                    requested.MatchesUrl(core.Source))
                {
                    BilibiliSample sample;
                    if (TryReadSample(json, response, out sample))
                        return sample;
                    RoomLog.Write("BILI_SAMPLE_INVALID_IDENTITY " + requested.WebIdentity + " p=" + requested.Part);
                    Error = "无法确认这个 B 站分集的编号，请重新打开或检查链接。";
                    core.IsMuted = true;
                }
            }
            catch (Exception error)
            {
                if (!(error is COMException || error is InvalidOperationException || error is ArgumentException))
                    throw;
            }
            return null;
        }

        private static string CommandId(long id)
        {
            return id > 0 ? id.ToString(CultureInfo.InvariantCulture) : null;
        }

        public async Task<WorkSocialState> SocialAsync(string action, double right, string workKey)
        {
            if (disposed || alignmentOnly || navigating || core == null || Error != null ||
                source == null || !source.MatchesUrl(core.Source))
                return null;
            var requested = source;
            var revision = generation;
            var navigation = currentNavigation;
            try
            {
                var result = await BilibiliInteractions.SocialAsync(core, requested, action, right, workKey);
                return !disposed && !navigating && revision == generation && navigation == currentNavigation &&
                    requested.MatchesUrl(core.Source) ? result : null;
            }
            catch (Exception error)
            {
                if (!(error is COMException || error is InvalidOperationException || error is ArgumentException))
                    throw;
                return null;
            }
        }

        public async Task<BilibiliInteractions> ReadInteractionsAsync()
        {
            if (disposed || alignmentOnly || navigating || core == null || Error != null ||
                source == null || !source.MatchesUrl(core.Source))
                return null;
            var requested = source;
            var revision = generation;
            var navigation = currentNavigation;
            try
            {
                var result = await BilibiliInteractions.ReadAsync(core, requested);
                return !disposed && !navigating && revision == generation && navigation == currentNavigation &&
                    requested.MatchesUrl(core.Source) ? result : null;
            }
            catch (Exception error)
            {
                if (!(error is COMException || error is InvalidOperationException || error is ArgumentException))
                    throw;
                return null;
            }
        }

        public async Task<bool> EditDanmakuAsync(string id, object value)
        {
            if (!watchInput || disposed || navigating || core == null || Error != null || source == null ||
                !source.MatchesUrl(core.Source))
                return false;
            var requested = source;
            var revision = generation;
            var settings = Settings;
            var command = json.Serialize(new
            {
                bvid = requested.Bvid, part = requested.Part, cid = CommandId(requested.Cid),
                episodeId = CommandId(requested.EpisodeId), seasonId = CommandId(requested.SeasonId),
                settings, id, value
            });
            try
            {
                var response = await core.ExecuteScriptAsync("window.__twinPlayDanmaku && window.__twinPlayDanmaku(" + command + ")");
                return !disposed && !navigating && revision == generation && settings == Settings &&
                    requested.MatchesUrl(core.Source) && response == "true";
            }
            catch (Exception error)
            {
                if (!(error is COMException || error is InvalidOperationException || error is ArgumentException))
                    throw;
                return false;
            }
        }

        internal static bool TryReadSample(JavaScriptSerializer serializer, string response, out BilibiliSample sample)
        {
            sample = null;
            try
            {
                var payload = serializer.Deserialize<BilibiliSample>(response);
                if (payload != null)
                {
                    if (payload.InvalidIdentity || payload.Cid < 0 || payload.EpisodeId < 0 || payload.SeasonId < 0 ||
                        payload.Ready && payload.Cid == 0)
                        return false;
                    if (payload.Parts != null)
                    {
                        foreach (var part in payload.Parts)
                            if (part == null || part.Cid <= 0)
                                return false;
                    }
                }
                sample = payload;
                return true;
            }
            catch (Exception error)
            {
                // Framework TypeConverter wraps malformed numeric fields in a plain Exception.
                if (!(error is ArgumentException || error is InvalidOperationException || error is FormatException ||
                    error is OverflowException || error.InnerException is FormatException || error.InnerException is OverflowException))
                    throw;
                return false;
            }
        }

        public async Task<AlignmentSample> CaptureAsync(long serial)
        {
            if (disposed || navigating || core == null || Error != null || Settings || !source.MatchesUrl(core.Source))
                return null;
            var revision = generation;
            var requested = source;
            try
            {
                var command = json.Serialize(new
                {
                    bvid = requested.Bvid, part = requested.Part, cid = CommandId(requested.Cid),
                    episodeId = CommandId(requested.EpisodeId), seasonId = CommandId(requested.SeasonId), serial,
                    maxDimension = ComparisonFrame.MaxDimension, maxBase64 = (ComparisonFrame.MaxBytes + 2) / 3 * 4
                });
                var response = await core.ExecuteScriptAsync("window.__twinPlayFrame && window.__twinPlayFrame(" + command + ")");
                if (!disposed && revision == generation && !navigating && !Settings && requested.MatchesUrl(core.Source))
                {
                    var frame = json.Deserialize<BilibiliAlignmentFrame>(response);
                    return frame == null ? null : frame.ToSample();
                }
            }
            catch (Exception error)
            {
                if (!(error is COMException || error is InvalidOperationException || error is ArgumentException ||
                    error is FormatException))
                    throw;
            }
            return null;
        }

        public async Task<BilibiliAlignmentFrame> ReadAlignmentAsync(double position, long serial)
        {
            if (!alignmentOnly || disposed || navigating || core == null || Error != null ||
                !source.MatchesUrl(core.Source))
                return null;
            var revision = generation;
            var requested = source;
            try
            {
                var command = json.Serialize(new
                {
                    bvid = requested.Bvid, part = requested.Part, cid = CommandId(requested.Cid),
                    episodeId = CommandId(requested.EpisodeId), seasonId = CommandId(requested.SeasonId), position, serial,
                    maxDimension = ComparisonFrame.MaxDimension, maxBase64 = (ComparisonFrame.MaxBytes + 2) / 3 * 4
                });
                var response = await core.ExecuteScriptAsync("window.__twinPlayAlignment && window.__twinPlayAlignment(" + command + ")");
                if (!disposed && revision == generation && !navigating && requested.MatchesUrl(core.Source))
                    return json.Deserialize<BilibiliAlignmentFrame>(response);
            }
            catch (Exception error)
            {
                if (!(error is COMException || error is InvalidOperationException || error is ArgumentException ||
                    error is FormatException))
                    throw;
            }
            return null;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            generation++;
            if (attached != null)
                attached.TrySetResult(false);
            ((IDisposable)View).Dispose();
        }
    }

    internal sealed class BilibiliSample
    {
        public long Cid { get; set; }
        public long EpisodeId { get; set; }
        public long SeasonId { get; set; }
        public string ShowTitle { get; set; }
        public bool ListUnavailable { get; set; }
        public string Access { get; set; }
        public bool InvalidIdentity { get; set; }
        public bool Mismatch { get; set; }
        public bool MissingPart { get; set; }
        public bool Ready { get; set; }
        public bool Seeking { get; set; }
        public double Duration { get; set; }
        public double Position { get; set; }
        public bool Paused { get; set; }
        public bool Ended { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Frames { get; set; }
        public int Presented { get; set; }
        public BilibiliPart[] Parts { get; set; }
        public double Rate { get; set; }
        public bool SubtitleAvailable { get; set; }
        public bool SubtitleLoginRequired { get; set; }
        public BilibiliSubtitleOption[] SubtitleOptions { get; set; }
        public string Subtitle { get; set; }
        public bool? Danmaku { get; set; }
        public Dictionary<string, BilibiliDanmakuOption> DanmakuOptions { get; set; }
        public BilibiliQualitySample Quality { get; set; }
        public string QualityDispatch { get; set; }

        public string AccessMessage
        {
            get
            {
                switch (Access)
                {
                    case "trial": return "B 站当前仅提供试看。请检查 B 站登录和会员权益。";
                    case "unavailable": return "B 站当前未提供正片播放。请检查片源的播放权限、地区或链接。";
                    default: return null;
                }
            }
        }
    }

    internal sealed class BilibiliQualitySample
    {
        public int? Selected { get; set; }
        public int? Actual { get; set; }
        public BilibiliQualityOption[] Options { get; set; }
    }

    internal sealed class BilibiliQualityOption
    {
        public int Id { get; set; }
        public string Label { get; set; }
        public string Badge { get; set; }
        public bool Login { get; set; }
        public bool Disabled { get; set; }
    }

    internal sealed class BilibiliSubtitleOption
    {
        public string Id { get; set; }
        public string Label { get; set; }
    }

    internal sealed class BilibiliDanmakuOption
    {
        public bool? Checked { get; set; }
        public double? Position { get; set; }
        public string Label { get; set; }
        public string Unavailable { get; set; }
    }

    internal sealed class BilibiliPart
    {
        public int Part { get; set; }
        public long Cid { get; set; }
        public long EpisodeId { get; set; }
        public string Bvid { get; set; }
        public string Title { get; set; }
    }

    internal sealed class BilibiliAlignmentFrame
    {
        public string Jpeg { get; set; }
        public string Status { get; set; }
        public double Duration { get; set; }
        public double Position { get; set; }

        public AlignmentSample ToSample()
        {
            if (string.IsNullOrEmpty(Jpeg) || !PlaybackState.IsValidPosition(Position))
                return null;
            var bytes = Convert.FromBase64String(Jpeg);
            return bytes.Length >= 4 && bytes.Length <= ComparisonFrame.MaxBytes
                ? new AlignmentSample(Position, bytes) : null;
        }
    }
}
