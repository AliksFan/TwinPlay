using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using VisualTreeHelper = System.Windows.Media.VisualTreeHelper;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private const double DriftTolerance = 0.33;
        private const double SeekTolerance = 0.04;
        private readonly Grid surface;
        private readonly Slider slider;
        private readonly Button play, previousEpisode, nextEpisode;
        private readonly TextBlock time;
        private readonly TextBlock status;
        private readonly TextBlock name;
        private readonly TextBlock episodeName;
        private readonly TextBlock message;
        private readonly Border cover;
        private readonly Grid playbackBar;
        private readonly TextBox offsetInput;
        private readonly Button applyOffset;
        private readonly Button resetOffset;
        private readonly DispatcherTimer timer;
        private readonly Action<PlaybackAction, double, long> request;
        private readonly Action<long> reportVideoEnd;
        private LibVLC engine;
        private Task<LibVLC> engineOpening;
        private VideoView view;
        private MediaPlayer player;
        private double localVideoAspect;
        private EpisodeSource source;
        private PlaybackState state;
        private BilibiliBrowser web;
        private BilibiliBrowser webSampling;
        private bool webRetriedIdentity;
        private string webAccess;
        private long webSerial;
        private long webApplied;
        private long webEndedTimeline = -1;
        private double webSampleAfter;
        private double webOpening;
        private double duration;
        private double openDeadline;
        private double? openingPosition;
        private VlcBuffering vlcBuffering;
        private int requiredBuffering;
        private double lastSeek;
        private double appliedRate;
        private double? webPosition;
        private bool inRoom;
        private bool holdingForSolo;
        private bool canControl;
        private bool playingLocally;
        private bool atEnd;
        private bool dragging;
        private bool updatingSlider;
        private int mediaGeneration;

        public RoomPlayer(Window window, Action<PlaybackAction, double, long> request, Action<long> reportVideoEnd)
        {
            this.request = request;
            this.reportVideoEnd = reportVideoEnd;
            surface = (Grid)window.FindName("VideoSurface");
            surface.SizeChanged += delegate { LayoutLocalVideo(); };
            window.DpiChanged += delegate { LayoutLocalVideo(); };
            slider = (Slider)window.FindName("SeekVideo");
            play = (Button)window.FindName("TogglePlay");
            previousEpisode = (Button)window.FindName("PreviousEpisode");
            nextEpisode = (Button)window.FindName("NextEpisode");
            time = (TextBlock)window.FindName("PlayerTime");
            status = (TextBlock)window.FindName("PlayerStatus");
            name = (TextBlock)window.FindName("MediaName");
            episodeName = (TextBlock)window.FindName("EpisodeName");
            message = (TextBlock)window.FindName("MediaMessage");
            cover = (Border)window.FindName("MediaCover");
            playbackBar = (Grid)window.FindName("PlaybackBar");
            offsetInput = (TextBox)window.FindName("PersonalOffset");
            applyOffset = (Button)window.FindName("ApplyPersonalOffset");
            resetOffset = (Button)window.FindName("ResetPersonalOffset");
            InitializePlayerControls(window);
            InitializeBiliQuality();
            applyOffset.Click += delegate { ApplyOffset(false); };
            resetOffset.Click += delegate { ApplyOffset(true); };
            offsetInput.KeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Key == Key.Enter)
                {
                    ApplyOffset(false);
                    args.Handled = true;
                }
            };

            play.Click += delegate { TogglePlayback(); };
            previousEpisode.Click += delegate { RequestRoomControl(PlaybackAction.PreviousEpisode, state.PreviousSlot); };
            nextEpisode.Click += delegate { RequestRoomControl(PlaybackAction.NextEpisode, state.NextSlot); };
            slider.PreviewMouseLeftButtonDown += StartSeek;
            slider.PreviewMouseMove += MoveSeek;
            slider.PreviewMouseLeftButtonUp += FinishSeek;
            slider.LostMouseCapture += delegate { dragging = false; Update(); };
            slider.ValueChanged += delegate
            {
                if (dragging)
                    ShowTime(slider.Value);
                else if (CanOperate && !updatingSlider)
                    SeekRoom(slider.Value);
            };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += delegate { Update(); };
            window.Closed += delegate
            {
                timer.Stop();
                CloseMedia();
                if (engine != null)
                    engine.Dispose();
            };
            UpdateControls();
        }

        private bool CanOperate
        {
            get { return !holdingForSolo && canControl && duration > 0 && state != null && (web == null || !web.Settings); }
        }

        public void SetRoomAccess(bool shared, bool allowed)
        {
            bool changed = inRoom != shared;
            inRoom = shared;
            canControl = allowed;
            if (changed)
            {
                ResetOffsetInput();
                if (state != null && (source == null || !source.IsAvailable))
                    ShowMissingSource();
            }
            UpdateControls();
        }

        public async Task<double> PauseAtDisplayedPosition()
        {
            holdingForSolo = true;
            UpdateControls();
            double fallback = Math.Max(0, state.PositionAt(PlaybackState.Now) + PersonalOffset);
            if (player != null && duration > 0)
            {
                player.SetPause(true);
                playingLocally = false;
                long time = player.Time;
                return time >= 0 ? time / 1000.0 : Math.Min(fallback, duration);
            }
            if (web != null && duration > 0)
            {
                webSerial++;
                var hold = web.StepAsync(0, false, webSerial, false, hold: true);
                if (await Task.WhenAny(hold, Task.Delay(1500)) == hold)
                {
                    var sample = await hold;
                    if (sample != null && sample.Cid == source.Cid && sample.Duration > 0 && sample.Paused)
                        return sample.Position;
                }
                return webPosition ?? Math.Min(fallback, duration);
            }
            return fallback;
        }

        public PlaybackState SnapshotForSolo()
        {
            double position = Math.Max(0, state.PositionAt(PlaybackState.Now) + PersonalOffset);
            if (duration > 0)
            {
                if (player != null && player.Time >= 0)
                    position = player.Time / 1000.0;
                else if (webPosition.HasValue)
                    position = webPosition.Value;
                position = Math.Min(position, duration);
            }
            return state.WithPlayhead(position, state.Playing && !atEnd);
        }

        public void SetState(PlaybackState next, EpisodeSource selected, bool reopen = false,
            bool joining = false, bool holdFrame = false)
        {
            bool newEpisode = state == null || state.Slot != next.Slot || !joining && state.EpisodeRun != next.EpisodeRun;
            bool moved = joining || state == null || state.Timeline != next.Timeline;
            bool changed = moved || state.Playing != next.Playing;
            bool sourceChanged = !ReferenceEquals(source, selected);
            state = next;
            holdingForSolo = false;

            if (newEpisode || reopen || sourceChanged)
            {
                source = selected;
                ResetOffsetInput();
                UpdateAlignmentIdentity();
                if (selected != null && selected.IsAvailable)
                {
                    if (selected.IsWeb)
                        OpenWeb(selected);
                    else
                        OpenMedia(selected.FilePath);
                    return;
                }
                CloseMedia();
                ShowMissingSource();
                RoomLog.Write("PLAYER_EPISODE_MISSING slot=" + state.Slot + " episodeRun=" + state.EpisodeRun);
                UpdateControls();
                return;
            }
            if (joining)
                UpdateAlignmentIdentity();
            if (changed)
            {
                webSerial++;
                webSampleAfter = 0;
                if (moved && web != null)
                    atEnd = false;
            }
            if (holdFrame)
            {
                if (duration > 0)
                    ShowPosition(Math.Min(next.Position, duration));
                ShowPlaybackControls();
                UpdateControls();
            }
            else
                Update(changed, checkLocalState: true, moved: moved);
        }

        private void ShowMissingSource()
        {
            bool empty = !inRoom && state.Slot == 1 && state.LastSlot == 1;
            SetMediaName(empty ? "" : "待选片");
            ShowMessage(empty ? "" : "本机还没有第 " + state.Slot + " 集。", offerSelection: true);
        }

        private async void OpenWeb(EpisodeSource selected)
        {
            var openingGeneration = mediaGeneration + 1;
            CloseMedia();
            if (mediaGeneration != openingGeneration)
                return;
            var opened = new BilibiliBrowser(watchInput: true);
            web = opened;
            opened.MediaInput += OnMediaInput;
            surface.Children.Add(opened.View);
            SetMediaName(selected.ShowTitle ?? selected.Title ?? selected.WebIdentity, selected.PartLabel,
                selected.ShowTitle != null && selected.Title != selected.ShowTitle ? selected.Title : null);
            webOpening = PlaybackState.Now;
            ShowMessage("正在打开 B 站视频…");
            UpdateControls();
            if (web == opened)
                await opened.OpenAsync(selected);
        }

        private void ToggleWebSettings()
        {
            if (web == null)
                return;
            bool open = !web.Settings;
            web.SetSettings(open);
            if (open)
                web.SetMuted(true);
            SetOfficialPage(open);
            if (open)
                HideMessage();
            else
            {
                Keyboard.Focus(chrome);
                if (duration == 0)
                    ShowMessage("正在打开 B 站视频…");
                // Returning from the official page reapplies the current room time immediately.
                webSerial++;
            }
            webSampleAfter = 0;
            UpdateControls();
        }

        private async void UpdateWeb()
        {
            var browser = web;
            if (browser == null || state == null || holdingForSolo)
                return;
            var now = PlaybackState.Now;
            if (browser.Error != null)
            {
                duration = 0;
                ResetWebQuality(browser.Error);
                DisableDanmaku("B 站播放器打开失败。重新打开片源后可读取弹幕设置。");
                if (!browser.Settings)
                {
                    browser.View.Visibility = Visibility.Hidden;
                    ShowMessage(browser.Error, offerSelection: true);
                }
                UpdateControls();
                return;
            }
            if (duration == 0 && webAccess == null && now - webOpening > 25 && !browser.Settings)
                ShowMessage("B 站视频还未就绪。可检查网络、登录状态或重新打开片源。");
            ExpireWebQuality(now);
            if (webSampling == browser || now < webSampleAfter)
                return;
            var room = state;
            var serial = webSerial;
            var target = room.PositionAt(now) + PersonalOffset;
            var localPlay = room.Playing && target >= 0;
            var quality = pendingWebQuality;
            var qualityRequest = quality.HasValue ? webQualityRequest : 0;
            webSampling = browser;
            webSampleAfter = now + 0.18;
            BilibiliSample sample;
            try
            {
                sample = await browser.StepAsync(target, localPlay, serial, source.Cid == 0, room.Rate,
                    volume.Value / 100, muted, webSubtitle, danmakuOptions: danmakuPanel.IsVisible,
                    quality: quality, qualityRequest: qualityRequest);
            }
            finally { if (webSampling == browser) webSampling = null; }
            if (web != browser || serial != webSerial || sample == null || holdingForSolo)
                return;
            var access = sample.AccessMessage;
            if (access != null)
            {
                if (webAccess != sample.Access)
                {
                    RoomLog.Write("BILI_PLAYBACK_ACCESS " + source.WebIdentity + " " + sample.Access);
                    ResetWebQuality(access);
                }
                webAccess = sample.Access;
                duration = 0;
                DisableDanmaku("当前 B 站片源的访问受限，无法读取弹幕设置。");
                browser.SetMuted(true);
                if (!browser.Settings)
                {
                    browser.View.Visibility = Visibility.Hidden;
                    ShowMessage(access, offerSelection: true);
                }
                UpdateControls();
                return;
            }
            if (source.ResolvePlayback(sample))
                SetMediaName(source.ShowTitle ?? source.Title ?? source.WebIdentity, source.PartLabel,
                    source.ShowTitle != null && source.Title != source.ShowTitle ? source.Title : null);
            if (sample.Mismatch || sample.MissingPart || source.Cid != 0 && sample.Cid != 0 && sample.Cid != source.Cid)
            {
                ResetWebSubtitles();
                ResetWebQuality();
                DisableDanmaku("正在恢复指定分集，弹幕设置暂不可用。");
                duration = 0;
                UpdateControls();
                if (!browser.Settings)
                {
                    ShowMessage(source.IsBangumi ? "正在恢复房间指定的番剧…" : "正在恢复房间指定的 B 站分 P…");
                }
                if (!webRetriedIdentity)
                {
                    webRetriedIdentity = true;
                    RoomLog.Write("BILI_IDENTITY_RELOAD " + source.WebIdentity + " p=" + source.Part + " cid=" + source.Cid);
                    await browser.OpenAsync(source);
                }
                else if (!browser.Settings)
                {
                    ShowMessage(source.IsBangumi ? "B 站页面没有打开指定的番剧，请重新打开这个来源。" :
                        "B 站页面没有打开指定的 P，请重新打开这个来源。", offerSelection: true);
                    UpdateControls();
                }
                return;
            }
            if (sample.Ready)
            {
                webRetriedIdentity = false;
                webAccess = null;
            }
            if (!browser.Settings)
            {
                ReadWebQuality(sample, qualityRequest);
                if (RefreshPausedQualityFrame(sample, qualityRequest, room.Playing, now))
                {
                    await browser.OpenAsync(source);
                    return;
                }
                ReadWebSubtitles(sample);
                ReadDanmaku(sample);
            }
            bool opening = duration == 0;
            bool shouldPlay = localPlay && target < sample.Duration && !sample.Ended;
            bool applied = sample.Ready && sample.Paused == !shouldPlay &&
                (sample.Ended || Math.Abs(sample.Position - LocalPosition(target, sample.Duration)) < (shouldPlay ? 1 : 0.27));
            if (opening)
            {
                if (!applied)
                    return;
                HideMessage();
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "BILI_PLAYER_OPENED slot={0} episodeRun={1} bv={2} p={3} cid={4} frame={5}x{6} elapsed={7:F2} runtime={8}{9}",
                    room.Slot, room.EpisodeRun, source.Bvid, source.Part, sample.Cid, sample.Width, sample.Height,
                    now - webOpening, browser.RuntimeVersion, source.IsBangumi ? " source=" + source.WebIdentity : ""));
            }
            if (sample.Duration > 0 && sample.Duration != duration)
            {
                duration = sample.Duration;
                updatingSlider = true;
                slider.Maximum = duration;
                updatingSlider = false;
            }
            if (applied && (webApplied != serial || sample.Rate != appliedRate))
            {
                webApplied = serial;
                appliedRate = sample.Rate;
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "BILI_PLAYER_APPLIED slot={0} timeline={1} target={2:F3} actual={3:F3} playing={4} cid={5} rate={6:0.##}",
                    room.Slot, room.Timeline, target, sample.Position, !sample.Paused, sample.Cid, sample.Rate));
            }
            if (applied && !browser.Settings)
                browser.SetMuted(muted);
            atEnd = sample.Ended || target >= duration && sample.Ready && sample.Position >= duration - 0.25;
            if (sample.Cid == source.Cid && sample.Duration > 0 && (!source.IsBangumi || sample.Ready))
            {
                webPosition = sample.Position;
                ShowPosition(atEnd ? duration : sample.Position);
            }
            if (!opening && sample.Ended && room.Playing && target >= duration - 0.85 && webEndedTimeline != room.Timeline)
            {
                webEndedTimeline = room.Timeline;
                RoomLog.Write("PLAYER_VIDEO_ENDED BILI " + room);
                reportVideoEnd(room.Timeline);
            }
            UpdateControls();
        }

        private async void OpenMedia(string path)
        {
            CloseMedia();
            FindLocalSubtitles(path);
            SetMediaName(Path.GetFileNameWithoutExtension(path));
            ShowMessage("正在打开视频…");
            UpdateControls();
            int generation = mediaGeneration;
            var opening = engineOpening;
            try
            {
                if (engine == null)
                {
                    if (opening == null)
                        engineOpening = opening = Task.Run(() => VlcRuntime.Open());
                    engine = await opening;
                }
            }
            catch (DirectoryNotFoundException)
            {
                if (engineOpening == opening)
                    engineOpening = null;
                if (generation != mediaGeneration)
                    return;
                RoomLog.Write("PLAYER_ENGINE_MISSING");
                FailMedia(VlcRuntime.MissingMessage);
                return;
            }
            catch (Exception error)
            {
                if (!(error is VLCException || error is TypeInitializationException || error is BadImageFormatException ||
                    error is DllNotFoundException || error is FileLoadException || error is FileNotFoundException))
                    throw;
                if (engineOpening == opening)
                    engineOpening = null;
                if (generation != mediaGeneration)
                    return;
                RoomLog.Write("PLAYER_ENGINE_FAILED " + error.GetType().Name + " " + error.Message);
                FailMedia("无法启动 VLC 3 x64。请确认解压完整，并重启 TwinPlay。");
                return;
            }
            if (generation != mediaGeneration)
                return;

            var opened = new MediaPlayer(engine) { EnableKeyInput = false, EnableMouseInput = false };
            var buffering = new VlcBuffering();
            opened.Buffering += delegate(object sender, MediaPlayerBufferingEventArgs args) { buffering.Update(args.Cache); };
            opened.Vout += delegate
            {
                surface.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (player == opened && opened.VoutCount > 0)
                        ReadLocalVideoAspect();
                }));
            };
            vlcBuffering = buffering;
            player = opened;
            view = new VideoView { MediaPlayer = opened, Focusable = false };
            openDeadline = PlaybackState.Now + 12;
            view.Loaded += delegate
            {
                if (generation != mediaGeneration || player != opened || opened.Hwnd == IntPtr.Zero || openDeadline == 0)
                    return;
                using (var media = new Media(engine, path, FromType.FromPath))
                {
                    media.AddOption(":play-and-pause");
                    media.AddOption(":no-sub-autodetect-file");
                    // The native MP4 demux can reposition its clock and subtitle stream while
                    // leaving the old decoded picture on screen after a paused seek.
                    if (VlcRuntime.IsMp4Family(path))
                        media.AddOption(":demux=avformat");
                    if (!opened.Play(media))
                        FailMedia("VLC 无法打开此视频。");
                    else
                        opened.Mute = true;
                }
            };
            surface.Children.Add(view);
            UpdateControls();
        }

        private void FailMedia(string text)
        {
            CloseMedia();
            ShowMessage(text, offerSelection: true);
            UpdateControls();
        }

        private void ReadLocalVideoAspect()
        {
            using (var media = player.Media)
            {
                var tracks = media == null ? null : media.Tracks;
                if (tracks == null)
                    return;
                int selected = player.VideoTrack;
                var video = tracks.FirstOrDefault(track => track.TrackType == TrackType.Video && track.Id == selected);
                if (video.TrackType != TrackType.Video)
                    video = tracks.FirstOrDefault(track => track.TrackType == TrackType.Video);
                if (video.TrackType != TrackType.Video)
                    return;
                var format = video.Data.Video;
                if (format.Width == 0 || format.Height == 0)
                    return;
                double aspect = (double)format.Width / format.Height;
                if (format.SarNum > 0 && format.SarDen > 0)
                    aspect *= (double)format.SarNum / format.SarDen;
                if (format.Orientation >= VideoOrientation.LeftTop)
                    aspect = 1 / aspect;
                localVideoAspect = aspect;
            }
            LayoutLocalVideo();
        }

        private void LayoutLocalVideo()
        {
            double width = surface.ActualWidth, height = surface.ActualHeight;
            if (view == null || localVideoAspect <= 0 || width <= 0 || height <= 0)
                return;
            // Grow the native presenter around the viewport center. Its parent HWND clips
            // the excess without changing the source format VLC uses for snapshots.
            double extraX = Math.Max(0, height * localVideoAspect - width) / 2;
            double extraY = Math.Max(0, width / localVideoAspect - height) / 2;
            // Cover native integer rounding when VLC fits a picture to the presenter.
            var padding = VisualTreeHelper.GetDpi(surface);
            extraX += 2 / padding.DpiScaleX;
            extraY += 2 / padding.DpiScaleY;
            view.Margin = new Thickness(-extraX, -extraY, -extraX, -extraY);
        }

        private void SetMediaName(string title, string part = null, string detail = null)
        {
            Find<Border>("SourceTitle").Visibility = title.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            name.Text = title;
            string slot = "第 " + state.Slot + " 集";
            string label = part ?? slot;
            if (!string.IsNullOrWhiteSpace(detail))
                label += " · " + detail;
            if (part != null && part != slot)
                label += " · " + slot;
            episodeName.Text = label;
            System.Windows.Automation.AutomationProperties.SetHelpText(episodeName, slot);
        }

        private void ShowMessage(string text, bool offerSelection = false)
        {
            message.Text = text;
            message.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Find<WrapPanel>("ChooseMissing").Visibility = offerSelection ? Visibility.Visible : Visibility.Collapsed;
            cover.Visibility = Visibility.Visible;
            ShowPlaybackControls();
        }

        private void HideMessage()
        {
            cover.Visibility = Visibility.Collapsed;
            if (web != null)
                web.View.Visibility = Visibility.Visible;
            ShowPlaybackControls();
        }

        private void CloseMedia()
        {
            ResetSubtitles();
            appliedRate = 0;
            ResetDanmaku();
            mediaGeneration++;
            webSerial++;
            webEndedTimeline = -1;
            webSampleAfter = 0;
            webRetriedIdentity = false;
            webAccess = null;
            webPosition = null;
            var closingWeb = web;
            web = null;
            ResetWebQuality();
            if (closingWeb != null)
            {
                surface.Children.Remove(closingWeb.View);
                if (closingWeb.Settings)
                    SetOfficialPage(false);
            }
            if (player != null)
            {
                player.Stop();
                view.MediaPlayer = null;
                surface.Children.Remove(view);
                view.Dispose();
                player.Dispose();
                view = null;
                player = null;
                localVideoAspect = 0;
            }
            openDeadline = 0;
            openingPosition = null;
            vlcBuffering = null;
            requiredBuffering = 1;
            duration = 0;
            atEnd = false;
            playingLocally = false;
            lastSeek = 0;
            if (dragging)
            {
                dragging = false;
                slider.ReleaseMouseCapture();
            }
            updatingSlider = true;
            slider.Value = 0;
            slider.Maximum = 1;
            updatingSlider = false;
            if (closingWeb != null)
                closingWeb.Dispose();
        }

        private void Update(bool changed = false, bool checkLocalState = false, bool moved = false)
        {
            UpdatePlaybackControls();
            if (web != null)
            {
                UpdateWeb();
                return;
            }
            var nativeState = player == null ? VLCState.NothingSpecial : player.State;
            if (nativeState == VLCState.Error)
            {
                RoomLog.Write("PLAYER_FAILED VLC");
                FailMedia("VLC 无法播放此文件。请检查文件或换一个视频。");
                return;
            }
            bool opened = openDeadline != 0 && CheckOpening();
            changed = opened || changed;
            if (duration > 0 && state != null)
            {
                var now = PlaybackState.Now;
                if (state.Rate != appliedRate && player.SetRate((float)state.Rate) == 0)
                {
                    appliedRate = state.Rate;
                    RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                        "VLC_PLAYER_RATE slot={0} requested={1:0.##} actual={2:0.##}", state.Slot, appliedRate, player.Rate));
                }
                UpdateLocalSubtitles(now);
                var target = state.PositionAt(now) + PersonalOffset;
                var desired = LocalPosition(target, duration);
                if (atEnd && moved && target < duration)
                {
                    // A paused seek can update VLC's clock while its video output still holds the end frame.
                    RoomLog.Write("PLAYER_REOPEN_AFTER_END nativeState=" + nativeState);
                    OpenMedia(source.FilePath);
                    return;
                }
                var actualPosition = Math.Max(0, player.Time / 1000.0);
                bool reachedRoomEnd = target >= duration;
                bool naturalEnd = !changed && !atEnd && playingLocally && state.Playing &&
                    (nativeState == VLCState.Ended || reachedRoomEnd && actualPosition >= Math.Max(0, duration - 0.28));
                bool ended = atEnd || naturalEnd || reachedRoomEnd && (changed || !playingLocally || !state.Playing);
                bool shouldPlay = state.Playing && target >= 0 && !ended;
                var offset = Math.Abs(actualPosition - desired);
                bool modeChanged = shouldPlay != playingLocally;
                bool modeMismatch = checkLocalState && !dragging &&
                    (shouldPlay ? nativeState == VLCState.Paused : nativeState == VLCState.Playing);
                bool immediateSeek = (changed || atEnd != ended || modeChanged) && offset > SeekTolerance;
                bool correctDrift = !dragging && !ended && (shouldPlay || checkLocalState) &&
                    offset > DriftTolerance && now - lastSeek >= 1;
                if (!shouldPlay && (modeChanged || modeMismatch))
                    player.SetPause(true);
                if (immediateSeek || correctDrift)
                {
                    SeekVlc(desired, now);
                    if (checkLocalState && !immediateSeek)
                        RoomLog.Write("PLAYER_SYNC_CORRECTION " + offset.ToString("F3", CultureInfo.InvariantCulture));
                }
                if (shouldPlay && (modeChanged || modeMismatch))
                    player.SetPause(false);
                if (opened)
                    ApplyAudio();

                playingLocally = shouldPlay;
                atEnd = ended;
                ShowPosition(atEnd ? duration : Math.Max(0, player.Time / 1000.0));
                if (naturalEnd)
                {
                    RoomLog.Write("PLAYER_VIDEO_ENDED " + state);
                    reportVideoEnd(state.Timeline);
                }
            }
            else if (opened)
            {
                player.SetPause(true);
                ApplyAudio();
                playingLocally = false;
            }
            UpdateControls();
        }

        private bool CheckOpening()
        {
            var length = player.Length;
            var nativeState = player.State;
            var now = PlaybackState.Now;
            player.Mute = true;
            if (state != null && length > 0 && player.VoutCount > 0 && player.IsSeekable && player.CanPause &&
                VlcReady && now < openDeadline)
            {
                if (nativeState != VLCState.Paused)
                {
                    if (nativeState == VLCState.Playing)
                        player.SetPause(true);
                    return false;
                }

                var lengthSeconds = length / 1000.0;
                var target = state.PositionAt(now) + PersonalOffset;
                var desired = LocalPosition(target, lengthSeconds);
                bool holding = !state.Playing || target <= 0 || target >= lengthSeconds;
                if (!openingPosition.HasValue || holding && Math.Abs(desired - openingPosition.Value) > SeekTolerance)
                {
                    // A startup time can report the seek target while VLC is already displaying a later picture.
                    // Explicitly seek from the paused input and wait for the resulting decoder buffering cycle.
                    openingPosition = desired;
                    SeekVlc(desired, now);
                    return false;
                }
                openDeadline = 0;
                duration = lengthSeconds;
                ReadLocalVideoAspect();
                updatingSlider = true;
                slider.Maximum = duration;
                updatingSlider = false;
                HideMessage();
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture, "PLAYER_OPENED slot={0} episodeRun={1} target={2:F3} playing={3}",
                    state.Slot, state.EpisodeRun, target, state.Playing));
                return true;
            }
            if (now >= openDeadline)
            {
                RoomLog.Write("PLAYER_OPEN_TIMEOUT state=" + player.State + " vout=" + player.VoutCount +
                    " seekable=" + player.IsSeekable + " pausable=" + player.CanPause + " hasLength=" + (length > 0));
                FailMedia("视频打开超时，或文件不支持暂停和跳转。");
            }
            return false;
        }

        private bool VlcReady
        {
            get { return vlcBuffering != null && vlcBuffering.Completed >= requiredBuffering; }
        }

        private void SeekVlc(double position, double now)
        {
            requiredBuffering = vlcBuffering.Completed + 1;
            player.Time = (long)Math.Round(position * 1000);
            lastSeek = now;
        }

        private sealed class VlcBuffering
        {
            private int completed;

            public int Completed { get { return Volatile.Read(ref completed); } }

            public void Update(float percent)
            {
                if (percent >= 100)
                    Interlocked.Increment(ref completed);
            }
        }

        private static double LocalPosition(double roomPosition, double clipDuration)
        {
            // A shorter local clip holds its last picture while the room clock can continue.
            return Math.Max(0, Math.Min(roomPosition, clipDuration - Math.Min(0.09, clipDuration / 8)));
        }

        private void UpdateControls()
        {
            UpdateSharedControls();
            play.IsEnabled = slider.IsEnabled = CanOperate;
            bool canSwitchEpisode = !holdingForSolo && canControl && state != null && (web == null || !web.Settings);
            previousEpisode.IsEnabled = canSwitchEpisode && state.PreviousSlot != 0;
            nextEpisode.IsEnabled = canSwitchEpisode && state.NextSlot != 0;
            offsetInput.IsEnabled = applyOffset.IsEnabled = resetOffset.IsEnabled = inRoom && source != null && !holdingForSolo;
            if (!CanOperate && dragging)
                slider.ReleaseMouseCapture();
            var icon = state != null && state.Playing ? PauseIcon : PlayIcon;
            if (playIcon.Data != icon)
            {
                playIcon.Data = icon;
                System.Windows.Automation.AutomationProperties.SetName(play, icon == PauseIcon ? "暂停" : "播放");
            }
            var text = inRoom ? canControl ? "可控制播放" : "跟随观看" : "单人观看";
            if (state != null)
                text += (inRoom ? " · 房间" : " · ") + (state.Playing ? "播放中" : "已暂停");
            if (inRoom && source != null)
                text += " · 个人偏移 " + SignedOffset(PersonalOffset) + " 秒";
            if (atEnd)
                text += web == null ? " · 本地视频已结束" : " · B 站视频已结束";
            else if (state != null && source != null && state.PositionAt(PlaybackState.Now) + PersonalOffset < 0)
                text += " · 等待片头";
            if (offsetInvalid)
                text += " · 请输入 ±86400 内的秒数";
            if (subtitleError != null)
                text += " · " + subtitleError;
            // The native presenter draws above WPF while it loads the first frame.
            if (web != null && !web.Settings && duration == 0 && web.View.IsVisible)
                text += " · " + message.Text;
            if (status.Text != text)
                status.Text = text;
            if (duration == 0)
                time.Text = "— / —";
        }

        private void ShowPosition(double position)
        {
            if (dragging)
                return;
            updatingSlider = true;
            slider.Value = position;
            updatingSlider = false;
            ShowTime(position);
        }

        private void ShowTime(double position)
        {
            time.Text = FormatTime(position) + " / " + FormatTime(duration);
        }

        private string FormatTime(double seconds)
        {
            var format = duration >= 3600 ? @"h\:mm\:ss" : @"mm\:ss";
            var value = TimeSpan.FromSeconds(Math.Floor(seconds));
            if (value.TotalDays >= 1)
                return ((int)value.TotalHours).ToString(CultureInfo.InvariantCulture) + value.ToString(@"\:mm\:ss");
            return value.ToString(format, CultureInfo.InvariantCulture);
        }

        private void StartSeek(object sender, MouseButtonEventArgs args)
        {
            if (!CanOperate)
                return;
            slider.Focus();
            dragging = slider.CaptureMouse();
            if (dragging)
                SetSeekPreview(args);
            args.Handled = true;
        }

        private void MoveSeek(object sender, MouseEventArgs args)
        {
            if (dragging)
                SetSeekPreview(args);
        }

        private void FinishSeek(object sender, MouseButtonEventArgs args)
        {
            if (!dragging)
                return;
            SetSeekPreview(args);
            var position = slider.Value;
            ShowPlaybackControls();
            slider.ReleaseMouseCapture();
            if (slider.IsKeyboardFocused)
                Keyboard.Focus(chrome);
            if (CanOperate)
                SeekRoom(position);
            args.Handled = true;
        }

        private void SetSeekPreview(MouseEventArgs args)
        {
            var track = (Track)slider.Template.FindName("PART_Track", slider);
            var thumbWidth = track.Thumb.ActualWidth;
            var width = track.ActualWidth - thumbWidth;
            if (width > 0)
            {
                var proportion = (args.GetPosition(track).X - thumbWidth / 2) / width;
                slider.Value = slider.Maximum * Math.Max(0, Math.Min(1, proportion));
            }
        }
    }
}
