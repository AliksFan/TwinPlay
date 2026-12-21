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
        private readonly Action<long> selectCinemaEntry;
        private LibVLC engine;
        private Task<LibVLC> engineOpening;
        private VideoView view;
        private MediaPlayer player;
        private EpisodeSource source;
        private PlaybackState state;
        private BilibiliBrowser web;
        private bool cinemaDecoded, cinemaFrameOutput;
        internal Action<string> StartupCinemaSettled { get; set; }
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
        private bool roomHost;
        private bool holdingForSolo;
        private bool canControl;
        private bool playingLocally;
        private bool atEnd;
        private bool dragging;
        private bool updatingSlider;
        private int mediaGeneration;

        public RoomPlayer(Window window, Action<PlaybackAction, double, long> request, Action<long> reportVideoEnd,
            Action<long> selectCinemaEntry)
        {
            CinemaControls.Apply(window);
            this.request = request;
            this.reportVideoEnd = reportVideoEnd;
            this.selectCinemaEntry = selectCinemaEntry;
            surface = (Grid)window.FindName("VideoSurface");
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
            AttachMediaCover();
            AttachShortPlayerControls();
            AttachMediaWebViewAction();
            Find<Button>("RetryShortWork").Click += delegate { RetryCurrentPlayback(); };
            InitializeBiliQuality();
            applyOffset.Click += delegate { ApplyOffset(false); };
            resetOffset.Click += delegate { ApplyOffset(true); };
            offsetInput.KeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Key == Key.Enter)
                {
                    ApplyOffset(false);
                    if (!offsetInvalid)
                        ViewerFocus.ReturnToSurface(offsetInput);
                    args.Handled = true;
                }
            };

            foreach (var button in new[] { play, previousEpisode, nextEpisode })
            {
                ToolTipService.SetShowOnDisabled(button, true);
                button.IsEnabledChanged += delegate { UpdatePlaybackAccessHints(); };
            }
            play.Click += delegate { TogglePlayback(); };
            previousEpisode.Click += delegate { NavigateEpisode(false); };
            nextEpisode.Click += delegate { NavigateEpisode(true); };
            slider.PreviewMouseLeftButtonDown += StartSeek;
            slider.PreviewMouseMove += MoveSeek;
            slider.PreviewMouseLeftButtonUp += FinishSeek;
            slider.LostMouseCapture += delegate
            {
                if (dragging)
                {
                    dragging = false;
                    Update();
                }
            };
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
                ClearSoloShortPages("close");
                if (shortMemoryNotification != null) shortMemoryNotification.Dispose();
                ClearShortHistoryViews();
                SetShortPreloadWorks(Enumerable.Empty<ShortWork>());
                CloseMedia();
                if (engine != null)
                    engine.Dispose();
            };
            UpdateControls();
        }

        private void NavigateEpisode(bool forward)
        {
            if (!(forward ? nextEpisode : previousEpisode).IsEnabled)
                return;
            if (state.Viewing != null && state.Viewing.Mode == RoomMode.Cinema)
            {
                long entry = CinemaNavigationTarget(state, forward);
                if (entry != 0)
                    selectCinemaEntry(entry);
                return;
            }
            RequestRoomControl(forward ? PlaybackAction.NextEpisode : PlaybackAction.PreviousEpisode,
                forward ? state.NextSlot : state.PreviousSlot);
        }

        private static long CinemaNavigationTarget(PlaybackState displayed, bool forward)
        {
            return displayed.Viewing.Cinema.At(forward ? displayed.NextSlot : displayed.PreviousSlot).Id;
        }

        private bool CanOperate
        {
            get { return !holdingForSolo && canControl && duration > 0 && state != null; }
        }

        public void SetRoomAccess(bool shared, bool allowed, bool asHost = false)
        {
            bool changed = inRoom != shared;
            inRoom = shared;
            roomHost = shared && asHost;
            canControl = allowed;
            if (changed)
            {
                freeCoverRosterSlot = 0;
                ClearSoloShortPages("room");
                ClearShortHistoryViews();
                SetShortPreloadWorks(Enumerable.Empty<ShortWork>());
                ResetOffsetInput();
                if (state != null && douyin == null && (source == null || !source.IsAvailable))
                    ShowMissingSource();
            }
            UpdateControls();
            UpdatePlaybackAccessHints();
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

        public double SoloResumePosition()
        {
            if (atEnd)
                return 0;
            var position = SnapshotForSolo().Position;
            return duration > 0 && position >= duration - 0.3 ? 0 : position;
        }

        public void SetState(PlaybackState next, EpisodeSource selected, bool reopen = false,
            bool joining = false, bool holdFrame = false, bool soloCurrentRemoved = false)
        {
            var oldView = state == null ? null : state.Viewing;
            var nextView = next.Viewing;
            var oldMode = oldView == null ? RoomMode.Free : oldView.Mode;
            var nextMode = nextView == null ? RoomMode.Free : nextView.Mode;
            bool soloAvailabilityChanged = !inRoom && nextMode == RoomMode.Free && state != null &&
                state.LastSlot != next.LastSlot;
            if (nextMode != RoomMode.ShortVideo)
                lastDouyinOpeningRoute = null;
            bool cinema = oldMode == RoomMode.Cinema && nextMode == RoomMode.Cinema;
            bool sameCinemaEntry = cinema && oldView.CurrentCinemaEntryId == nextView.CurrentCinemaEntryId &&
                oldView.CinemaFinished == nextView.CinemaFinished;
            var shortWork = nextMode == RoomMode.ShortVideo ? nextView.Short.Work : null;
            var oldShortWork = oldMode == RoomMode.ShortVideo ? oldView.Short.Work : null;
            bool sameShortWork = shortWork != null && oldShortWork != null && shortWork.Url == oldShortWork.Url;
            DouyinWork selectedDouyin = null;
            if (shortWork != null && shortWork.Platform == ShortPlatform.Douyin)
                DouyinWork.TryParse(shortWork.DouyinId, out selectedDouyin);
            bool slotChanged = state == null || state.Slot != next.Slot;
            if (slotChanged || oldMode != nextMode)
                freeCoverRosterSlot = 0;
            bool sameSoloWork = !inRoom && state != null && state.EpisodeRun == next.EpisodeRun &&
                selected != null && ReferenceEquals(source, selected);
            bool newEpisode = state == null || oldMode != nextMode || slotChanged && !sameCinemaEntry && !sameSoloWork ||
                cinema && !sameCinemaEntry || !joining && !sameShortWork && state.EpisodeRun != next.EpisodeRun;
            bool moved = joining || state == null || state.Timeline != next.Timeline;
            bool changed = moved || state.Playing != next.Playing;
            bool sourceChanged = !ReferenceEquals(source, selected) ||
                (douyinWork == null ? null : douyinWork.Id) != (selectedDouyin == null ? null : selectedDouyin.Id);
            if (sameShortWork && oldView.Short.Selection != nextView.Short.Selection)
                ResetWorkSocial();
            if (recoveringEnd && !recoveryWork.SameWork(PlaybackHealthKey.From(next)))
                recoveringEnd = false;
            if (changed)
                BeginPlaybackAlignment();
            if (soloCompletion && (moved || newEpisode || reopen || sourceChanged || inRoom))
            {
                soloCompletion = false;
                if (!newEpisode && !reopen && !sourceChanged)
                    HideMessage();
            }
            bool showRemoval = removedCurrent != soloCurrentRemoved && !inRoom;
            removedCurrent = soloCurrentRemoved;
            if (!cinema || !nextView.CinemaFinished)
                cinemaFinishedByEdit = false;
            else if (!oldView.CinemaFinished)
                cinemaFinishedByEdit = oldView.Cinema.Version != nextView.Cinema.Version;
            var retainShort = !joining && !reopen && shortWork != null && !sameShortWork ? oldShortWork : null;
            ApplyShortPresentation(oldMode == RoomMode.ShortVideo ? oldView.Short : null,
                nextMode == RoomMode.ShortVideo ? nextView.Short : null, joining);
            if (oldMode == RoomMode.ShortVideo && nextMode != RoomMode.ShortVideo)
            {
                if (!joining && !inRoom)
                    ParkSoloShort(oldShortWork);
                soloShortResumeSelection = 0;
            }
            else if (!inRoom && !joining && oldMode != RoomMode.ShortVideo && shortWork != null)
                soloShortResumeSelection = nextView.Short.Selection;
            state = next;
            if (oldMode == RoomMode.ShortVideo && nextMode != RoomMode.ShortVideo || joining && nextMode == RoomMode.ShortVideo)
            {
                ClearShortHistoryViews();
                SetShortPreloadWorks(Enumerable.Empty<ShortWork>());
            }
            holdingForSolo = false;

            if (newEpisode || reopen || sourceChanged || showRemoval)
            {
                source = selected;
                ResetOffsetInput();
                UpdateAlignmentIdentity();
                if (selectedDouyin != null)
                {
                    OpenDouyin(selectedDouyin, TakeShortPlayback(shortWork), retainShort: retainShort);
                    return;
                }
                if (selected != null && selected.IsAvailable)
                {
                    if (selected.IsWeb)
                    {
                        OpenWeb(selected, TakeShortPlayback(shortWork), retainShort);
                    }
                    else
                        OpenMedia(selected.FilePath);
                    return;
                }
                CloseMedia();
                ShowMissingSource();
                if (!IsShortVideo && StartupCinemaSettled != null)
                    StartupCinemaSettled("no-cinema");
                RoomLog.Write("PLAYER_EPISODE_MISSING slot=" + state.Slot + " episodeRun=" + state.EpisodeRun);
                UpdateControls();
                return;
            }
            if (slotChanged && (sameCinemaEntry || sameSoloWork))
            {
                SetEpisodeLabel(mediaPart, mediaDetail);
                UpdateAlignmentIdentity();
                if (source == null || !source.IsAvailable)
                    ShowMissingSource();
            }
            else if (soloAvailabilityChanged && source == null && !soloCompletion)
                ShowMissingSource();
            if (joining)
                UpdateAlignmentIdentity();
            if (changed)
            {
                webSerial++;
                webSampleAfter = 0;
                if (moved && (web != null || douyin != null))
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

        private bool soloCompletion;
        private bool removedCurrent;
        private bool cinemaFinishedByEdit;

        public void ShowSoloCompletion()
        {
            soloCompletion = true;
            ShowMessage("已看完最后一集。", offerEpisodes: true);
        }

        private bool freeRoomWaitingForSource;
        private string roomSyncStatus;

        public void SetRoomSyncStatus(string status)
        {
            if (roomSyncStatus == status)
                return;
            roomSyncStatus = status;
            UpdateMissingEpisodeProgress(PlaybackState.Now);
            UpdateControls();
        }

        public void SetFreeRoomWaitingForSource(bool waiting, bool rosterReceived)
        {
            int rosterSlot = rosterReceived && state != null ? state.Slot : freeCoverRosterSlot;
            if (freeRoomWaitingForSource == waiting && rosterSlot == freeCoverRosterSlot)
                return;
            freeRoomWaitingForSource = waiting;
            freeCoverRosterSlot = rosterSlot;
            if (inRoom && state != null && (state.Viewing == null || state.Viewing.Mode == RoomMode.Free) &&
                (source == null || !source.IsAvailable))
                ShowMissingSource();
        }

        private void ShowMissingSource()
        {
            if (source != null && source.FilePath != null && !source.IsAvailable)
            {
                SetMediaName(source.Label);
                ShowMessage("找不到文件 · " + source.Label, offerSelection: true, relocate: true);
                return;
            }
            if (removedCurrent)
            {
                SetMediaName("");
                ShowMessage("当前集已移除，后面没有分集。", offerEpisodes: true);
                return;
            }
            var viewing = state.Viewing;
            if (viewing != null && viewing.Mode == RoomMode.Cinema)
            {
                bool local = viewing.Cinema.At(state.Slot).Source.Kind == EpisodeKind.Local &&
                    viewing.CurrentCinemaEntryId != 0;
                SetMediaName("放映厅");
                if (inRoom && local && !viewing.CinemaFinished)
                    ShowRoomMissingCover();
                else
                    ShowMessage(viewing.CinemaFinished ? cinemaFinishedByEdit ? "当前集已移除，后面没有分集。" : "已看完最后一集。" :
                        local ? "本机缺片 · 为第 " + state.Slot + " 格选择本地视频。" : "等待全房选片",
                        offerSelection: local, offerEpisodes: viewing.CinemaFinished);
                return;
            }
            if (viewing != null && viewing.Mode == RoomMode.ShortVideo)
            {
                SetMediaName("短视频");
                if (viewing.Short.Work == null)
                    RefreshShortRoomPrompt();
                else
                    ShowPlaybackFailure("暂时无法打开房间指定的作品。");
                return;
            }
            bool home = !inRoom && state.Slot == 1 && state.LastSlot == 1;
            SetMediaName(home || inRoom ? "" : "待选片");
            if (home)
                ShowMessage("", presentation: MediaCoverMode.Home);
            else if (!inRoom)
                ShowMessage("本机还没有第 " + state.Slot + " 集。", offerSelection: true);
            else if (freeCoverRosterSlot != state.Slot)
                ShowMessage("正在获取房间片源…", offerSelection: true);
            else if (freeRoomWaitingForSource)
                ShowMessage("等待全房选片", offerSelection: true);
            else
                ShowRoomMissingCover();
        }

        private async void OpenWeb(EpisodeSource selected, ShortPreload prepared = null, ShortWork retainShort = null)
        {
            var openingGeneration = mediaGeneration + 1;
            CloseMedia(keepShortBackdrop: IsShortVideo && inRoom && shortSlide == null, retainShort: retainShort);
            if (mediaGeneration != openingGeneration)
            {
                if (prepared != null)
                    ReleaseShortPreload(prepared);
                return;
            }
            if (!WebViewRuntime.Current.State.CanUseWebView)
            {
                if (prepared != null)
                    ReleaseShortPreload(prepared);
                SetMediaName(selected.ShowTitle ?? selected.Title ?? selected.WebIdentity, selected.PartLabel);
                BlockWebPlayback();
                return;
            }
            var opened = prepared == null ? new BilibiliBrowser(watchInput: true, shortVideo: IsShortVideo,
                startupCinema: !IsShortVideo && StartupCinemaSettled != null) : prepared.Bilibili;
            web = opened;
            opened.MediaInput += OnMediaInput;
            opened.ShortcutInput += OnWebShortcut;
            if (prepared == null)
            {
                if (shortBackdrop == null && (!IsShortVideo || inRoom && !shortTransitionOwnsBackdrop))
                    surface.Children.Add(opened.View);
                else
                    MountShortPreload(opened.View);
            }
            opened.View.IsEnabled = true;
            SetMediaName(selected.ShowTitle ?? selected.Title ?? selected.WebIdentity, selected.PartLabel,
                selected.ShowTitle != null && selected.Title != selected.ShowTitle ? selected.Title : null);
            webOpening = PlaybackState.Now;
            TrackShortOpening(prepared);
            ShowMessage(IsShortVideo ? "画面准备中" : inRoom ? "正在加载 B 站视频…" : "正在打开 B 站视频…");
            UpdateControls();
            if (web == opened && prepared == null)
                await opened.OpenAsync(selected);
            if (web == opened && prepared != null)
                UpdateWeb();
        }

        public event Action<EpisodeSource, BilibiliSample> EpisodeNameResolved;

        private async void UpdateWeb()
        {
            var browser = web;
            if (browser == null || state == null || holdingForSolo)
                return;
            if (ShouldRetryShortCold(browser.Error != null))
            {
                RoomLog.Write("SHORT_PRELOAD_REOPEN url=" + openingShortUrl);
                OpenWeb(source);
                return;
            }
            var now = PlaybackState.Now;
            if (browser.Error != null)
            {
                duration = 0;
                ResetWebQuality(browser.Error);
                DisableDanmaku("B 站播放器打开失败。重新打开片源后可读取弹幕设置。");
                if (!browser.Settings)
                {
                    browser.View.Visibility = Visibility.Hidden;
                    ShowPlaybackFailure(browser.Error);
                }
                UpdateControls();
                return;
            }
            if (!browser.Settings && webAccess == null && now - webOpening > WebOpenTimeout &&
                (IsShortVideo ? !shortForegroundPresented : duration == 0))
                ShowPlaybackFailure(IsShortVideo ? "B 站迟迟没有呈现画面。" : "B 站视频尚未就绪。请重新加载或检查网络。");
            ExpireWebQuality(now);
            if (ShortHandoffPending || webSampling == browser || now < webSampleAfter)
                return;
            var room = state;
            var serial = webSerial;
            var target = (StartingShortAtSavedPosition ? room.Position : room.PositionAt(now)) + PersonalOffset;
            var localPlay = room.Playing && target >= 0;
            var quality = pendingWebQuality;
            var qualityRequest = quality.HasValue ? webQualityRequest : 0;
            webSampling = browser;
            webSampleAfter = now + ShortOpeningSampleInterval;
            BilibiliSample sample;
            try
            {
                sample = await browser.StepAsync(target, localPlay, serial, source.Cid == 0, room.Rate,
                    volume.Value / 100, muted || !shortForegroundPresented && openingShortUrl != null, webSubtitle,
                    danmakuOptions: danmakuPanel.IsVisible,
                    quality: quality, qualityRequest: qualityRequest, measurePresentation: CanMeasureShortPresentation,
                    firstShortFrame: IsShortVideo && !shortForegroundPresented, replayHistory: StartingShortAtSavedPosition,
                    measureCinema: !IsShortVideo && !cinemaFrameOutput &&
                        (StartupCinemaSettled != null || measureRecoveredWebFrame));
            }
            finally { if (webSampling == browser) webSampling = null; }
            if (web != browser || serial != webSerial || holdingForSolo)
                return;
            if (sample == null)
            {
                ObserveWebPlayback(false, false, false, target, 0);
                return;
            }
            ObserveShortOpeningStage(sample.OpeningStage);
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
                    ShowPlaybackFailure(sample.Access == "trial" ?
                        "B 站当前仅提供试看。请在右上角「账号管理」检查登录及会员权益。" : access);
                }
                UpdateControls();
                return;
            }
            if (source.ResolvePlayback(sample))
            {
                SetMediaName(source.ShowTitle ?? source.Title ?? source.WebIdentity, source.PartLabel,
                    source.ShowTitle != null && source.Title != source.ShowTitle ? source.Title : null);
                var resolved = EpisodeNameResolved;
                if (resolved != null && !IsShortVideo)
                    resolved(source, sample);
            }
            if (sample.Mismatch || sample.MissingPart || source.Cid != 0 && sample.Cid != 0 && sample.Cid != source.Cid)
            {
                if (ShouldRetryShortCold(true))
                {
                    RoomLog.Write("SHORT_PRELOAD_REOPEN url=" + openingShortUrl);
                    OpenWeb(source);
                    return;
                }
                ResetWebSubtitles();
                ResetWebQuality();
                DisableDanmaku("正在恢复指定分集，弹幕设置暂不可用。");
                duration = 0;
                UpdateControls();
                if (!browser.Settings)
                {
                    if (!webRetriedIdentity)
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
                    ShowPlaybackFailure(source.IsBangumi ? "B 站页面没有打开指定的番剧。" :
                        "B 站页面没有打开指定的分 P。");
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
            if (!browser.Settings && sample.Ready && !sample.Seeking)
            {
                ReadWebVideoAspect(sample.Width, sample.Height);
                ObserveShortForeground(browser.View, browser.NavigationStamp, sample.Frames, sample.Presented,
                    sample.Position, sample.Duration, sample.BufferedSeconds);
            }
            if (opening)
            {
                if (!applied)
                    return;
                if (!IsShortVideo)
                    HideMessage();
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "BILI_PLAYER_OPENED slot={0} episodeRun={1} bv={2} p={3} cid={4} frame={5}x{6} elapsed={7:F2} runtime={8}{9}",
                    room.Slot, room.EpisodeRun, source.Bvid, source.Part, sample.Cid, sample.Width, sample.Height,
                    now - webOpening, browser.RuntimeVersion, source.IsBangumi ? " source=" + source.WebIdentity : ""));
                browser.FlushOpeningTimings();
            }
            if (sample.Duration > 0 && sample.Duration != duration)
            {
                duration = sample.Duration;
                updatingSlider = true;
                slider.Maximum = duration;
                updatingSlider = false;
            }
            if (!IsShortVideo && !cinemaDecoded && sample.Frames > 0 && !browser.Settings)
            {
                cinemaDecoded = true;
                RoomLog.Write("BILI_CINEMA_DECODED slot=" + room.Slot + " episodeRun=" + room.EpisodeRun + " decoded=" + sample.Frames);
            }
            if (!IsShortVideo && !cinemaFrameOutput && applied && !browser.Settings &&
                sample.Frames > 0 && sample.Presented > 0 && browser.View.IsVisible &&
                cover.Visibility == Visibility.Collapsed &&
                Math.Abs(sample.CinemaFramePosition - sample.Position) < (shouldPlay ? 0.55 : 0.15))
            {
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "BILI_CINEMA_FRAME slot={0} episodeRun={1} decoded={2} compositor={3} position={4:F3}",
                    room.Slot, room.EpisodeRun, sample.Frames, sample.Presented, sample.CinemaFramePosition));
                ReportCinemaFrame("bili-frame");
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
                browser.SetMuted(muted || IsShortVideo && !shortForegroundPresented);
            atEnd = sample.Ended || target >= duration && sample.Ready && sample.Position >= duration - 0.25;
            if (sample.Cid == source.Cid && sample.Duration > 0 && (!source.IsBangumi || sample.Ready))
            {
                webPosition = sample.Position;
                ShowPosition(atEnd ? duration : sample.Position);
            }
            ObserveWebPlayback(sample.Ready && !sample.Seeking, sample.Paused, atEnd, target, sample.Position);
            if (!recoveringEnd && !opening && (!IsShortVideo || shortForegroundPresented) && sample.Ended && room.Playing &&
                target >= duration - 0.85 && webEndedTimeline != room.Timeline)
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
            RoomLog.Write("VLC_OPEN_START");
            FindLocalSubtitles(path);
            SetMediaName(Path.GetFileNameWithoutExtension(path));
            ShowMessage(inRoom ? "正在加载视频…" : "正在打开视频…");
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
                var fileOpen = System.Diagnostics.Stopwatch.StartNew();
                RoomLog.Write("VLC_MEDIA_PLAY_START");
                using (var media = new Media(engine, path, FromType.FromPath))
                {
                    media.AddOption(":play-and-pause");
                    media.AddOption(":no-sub-autodetect-file");
                    // The native MP4 demux can reposition its clock and subtitle stream while
                    // leaving the old decoded picture on screen after a paused seek.
                    if (VlcRuntime.IsMp4Family(path))
                        media.AddOption(":demux=avformat");
                    bool started = opened.Play(media);
                    RoomLog.Write("VLC_MEDIA_PLAY_RETURN started=" + started + " elapsedMs=" + fileOpen.ElapsedMilliseconds);
                    if (!started)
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
            ShowPlaybackFailure(text);
            UpdateControls();
        }

        private string mediaPart;
        private string mediaDetail;

        private void SetMediaName(string title, string part = null, string detail = null)
        {
            name.Text = title;
            mediaPart = part;
            mediaDetail = detail;
            SetEpisodeLabel(part, detail);
        }

        private void SetEpisodeLabel(string part, string detail)
        {
            if (IsShortVideo)
            {
                UpdateShortLeaderLabel();
                return;
            }
            name.Visibility = Visibility.Visible;
            UpdateSourceTitleVisibility(web != null && web.Settings);
            string slot = "第 " + state.Slot + " 格";
            string label = part ?? "";
            if (!string.IsNullOrWhiteSpace(detail))
                label = label.Length == 0 ? detail : label + " · " + detail;
            if (!currentEpisodeRowVisible && label != slot)
                label = label.Length == 0 ? slot : label + " · " + slot;
            episodeName.Text = label;
            episodeName.Visibility = label.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            System.Windows.Automation.AutomationProperties.SetHelpText(episodeName, slot);
        }

        private bool episodeListVisible, currentEpisodeRowVisible, currentFillVisible;
        private bool offerMissingActions, offerOpenEpisodes;

        public void SetEpisodePanelVisibility(bool listVisible, bool rowVisible, bool fillVisible)
        {
            episodeListVisible = listVisible;
            currentEpisodeRowVisible = rowVisible;
            currentFillVisible = fillVisible;
            if (state != null && !IsShortVideo)
            {
                SetEpisodeLabel(mediaPart, mediaDetail);
                UpdateEpisodeRecoveryActions();
            }
        }

        private void UpdateEpisodeRecoveryActions()
        {
            bool showMissing = offerMissingActions && !currentFillVisible && !IsShortVideo;
            Find<WrapPanel>("ChooseMissing").Visibility = showMissing ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("OpenEndedEpisodes").Visibility = offerOpenEpisodes && !episodeListVisible && !IsShortVideo
                ? Visibility.Visible : Visibility.Collapsed;

            bool clearResultInList = episodeListVisible && offerOpenEpisodes &&
                (removedCurrent || cinemaFinishedByEdit) && (!inRoom || canControl);
            bool inlineRecovery = offerMissingActions && currentFillVisible &&
                (!freeRoomWaitingForSource || state != null && state.Viewing != null && state.Viewing.Mode != RoomMode.Free);
            bool coverAreaOccupied = LayoutMediaCover(showMissing);
            bool hideCard = !IsShortVideo && (clearResultInList || inlineRecovery || coverAreaOccupied);
            Find<StackPanel>("MediaCoverContent").Visibility = hideCard ? Visibility.Hidden : Visibility.Visible;
            cover.Opacity = hideCard ? 0 : 1;
            cover.IsHitTestVisible = !hideCard;
        }

        private void ShowMessage(string text, bool offerSelection = false, bool offerRetry = false,
            bool relocate = false, bool offerEpisodes = false, MediaCoverMode presentation = MediaCoverMode.Message)
        {
            SetMediaCoverMode(presentation);
            UpdateMissingEpisodeProgress(PlaybackState.Now);
            message.Text = text;
            message.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            offerMissingActions = offerSelection;
            offerOpenEpisodes = offerEpisodes;
            UpdateEpisodeRecoveryActions();
            var viewing = state == null ? null : state.Viewing;
            bool cinema = viewing != null && viewing.Mode == RoomMode.Cinema;
            Find<Button>("StartShortRoom").Visibility = Visibility.Collapsed;
            Find<Button>("MediaWebViewAction").Visibility = Visibility.Collapsed;
            var retry = Find<Button>("RetryShortWork");
            retry.Content = IsShortVideo ? "重试" : "重新加载";
            retry.Visibility = offerRetry ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("ChooseMissingVideo").Content = presentation == MediaCoverMode.RoomMissing ? "选择本地视频" :
                relocate ? "重新定位" : cinema ? "补片" : "打开视频";
            Find<Button>("ChooseMissingBilibili").Visibility = cinema || relocate ? Visibility.Collapsed : Visibility.Visible;
            Find<Button>("ChooseMissingVideo").Visibility = !cinema || viewing.Cinema.At(state.Slot).Source.Kind == EpisodeKind.Local ?
                Visibility.Visible : Visibility.Collapsed;
            bool waitingForShortFrame = IsShortVideo && state.Viewing.Short.Work != null &&
                !playbackFailed && webAccess == null && (web != null || douyin != null);
            cover.Visibility = waitingForShortFrame ? Visibility.Collapsed : Visibility.Visible;
            RenderShortPages();
            ShowPlaybackControls();
        }

        private void HideMessage()
        {
            playbackFailed = false;
            SetMediaCoverMode(MediaCoverMode.Message);
            cover.Visibility = Visibility.Collapsed;
            if (web != null)
                web.View.Visibility = Visibility.Visible;
            if (douyin != null)
                douyin.View.Visibility = Visibility.Visible;
            OnShortPresentationVisible();
            ShowPlaybackControls();
        }

        private void CloseMedia(bool keepShortBackdrop = false, ShortWork retainShort = null)
        {
            PrepareShortMediaSwitch();
            keepShortBackdrop &= !shortTransitionOwnsBackdrop;
            bool holdPresentedFrame = keepShortBackdrop && shortForegroundPresented;
            if (!keepShortBackdrop)
                ReleaseShortBackdrop();
            if (!IsShortVideo)
                openingShortSelection = 0;
            ResetWorkSocial();
            ParkShortHistoryView(retainShort);
            shortPlayableStamp = 0;
            openingShortUrl = null;
            shortOpeningPath = ShortOpeningPath.Cold;
            shortHandoffPending = null;
            shortForegroundReadyNotified = shortForegroundPresented = false;
            ClosePlatformEffects(holdPresentedFrame);
            ResetSubtitles();
            ResetAudioTracks();
            appliedRate = 0;
            ResetDanmaku();
            mediaGeneration++;
            cinemaDecoded = cinemaFrameOutput = false;
            waitingForWebView = false;
            measureRecoveredWebFrame = false;
            playbackFailed = false;
            webHealthAt = 0;
            webSerial++;
            webEndedTimeline = -1;
            webSampleAfter = 0;
            webRetriedIdentity = false;
            webAccess = null;
            webPosition = null;
            var closingWeb = web;
            if (closingWeb != null && holdPresentedFrame && !closingWeb.Settings)
            {
                closingWeb.MediaInput -= OnMediaInput;
                closingWeb.ShortcutInput -= OnWebShortcut;
                closingWeb.HoldFrame();
                HoldShortBackdrop(closingWeb.View, closingWeb);
                closingWeb = null;
            }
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
            }
            videoAspect = 0;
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
            if (mediaCoverMode == MediaCoverMode.RoomMissing)
                UpdateMissingEpisodeProgress(PlaybackState.Now);
            UpdatePlaybackControls();
            CheckShortMemoryPressure();
            UpdateShortPreloadBudget();
            if (web != null)
            {
                UpdateWeb();
                return;
            }
            if (douyin != null)
            {
                UpdateDouyin();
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
                var desired = VlcTarget(target, duration);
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
                if (!cinemaFrameOutput && !immediateSeek && player.VoutCount > 0 && cover.Visibility == Visibility.Collapsed)
                    ObserveVlcCinemaFrame();

                if (shouldPlay && nativeState == VLCState.Playing && offset <= DriftTolerance && !immediateSeek && !correctDrift)
                    ObserveRecoveryProgress(actualPosition);
                playingLocally = shouldPlay;
                atEnd = ended;
                ShowPosition(atEnd ? duration : Math.Max(0, player.Time / 1000.0));
                if (naturalEnd && !recoveringEnd)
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

        private void ObserveVlcCinemaFrame()
        {
            using (var media = player.Media)
            {
                if (media == null)
                    return;
                var statistics = media.Statistics;
                if (statistics.DecodedVideo <= 0 || statistics.DisplayedPictures <= 0 || !view.IsVisible)
                    return;
                RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                    "VLC_CINEMA_FRAME slot={0} episodeRun={1} decoded={2} output={3} position={4:F3}",
                    state.Slot, state.EpisodeRun, statistics.DecodedVideo, statistics.DisplayedPictures, player.Time / 1000.0));
                ReportCinemaFrame("vlc-frame");
            }
        }

        private void ReportCinemaFrame(string reason)
        {
            cinemaFrameOutput = true;
            if (StartupCinemaSettled != null)
                StartupCinemaSettled(reason);
        }

        private bool CheckOpening()
        {
            var length = player.Length;
            var nativeState = player.State;
            var now = PlaybackState.Now;
            player.Mute = true;
            if (state != null && length > 0 && player.VoutCount > 0 && player.IsSeekable && player.CanPause &&
                now < openDeadline)
            {
                var lengthSeconds = length / 1000.0;
                var target = state.PositionAt(now) + PersonalOffset;
                var desired = VlcTarget(target, lengthSeconds);
                bool holding = !state.Playing || target <= 0 || target >= lengthSeconds;
                if (!VlcReady)
                {
                    // A seek just before the end can run out of packets while the room clock advances past it.
                    if (nativeState == VLCState.Paused && recoveringEnd && target >= lengthSeconds && openingPosition.HasValue &&
                        Math.Abs(desired - openingPosition.Value) > SeekTolerance && now - lastSeek >= .35)
                    {
                        openingPosition = desired;
                        SeekVlc(desired, now);
                    }
                    return false;
                }
                if (nativeState != VLCState.Paused)
                {
                    if (nativeState == VLCState.Playing)
                        player.SetPause(true);
                    return false;
                }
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
                    " seekable=" + player.IsSeekable + " pausable=" + player.CanPause + " hasLength=" + (length > 0) +
                    " timeMs=" + player.Time + " buffering=" + vlcBuffering.Completed + "/" + requiredBuffering);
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

        private double VlcTarget(double roomPosition, double clipDuration)
        {
            // The last packets of a shorter local clip may not complete VLC's paused seek buffer.
            // A recovery beyond that clip holds a decoded frame just before the tail.
            return recoveringEnd && roomPosition >= clipDuration
                ? clipDuration - Math.Min(1.5, clipDuration / 3)
                : LocalPosition(roomPosition, clipDuration);
        }

        private void UpdateEpisodeStepAccess()
        {
            bool available = !IsReadingWorkComments && !holdingForSolo && canControl && state != null && (web == null || !web.Settings);
            previousEpisode.IsEnabled = available && state.PreviousSlot != 0;
            nextEpisode.IsEnabled = available && state.NextSlot != 0;
            previousEpisode.Visibility = !IsShortVideo && previousEpisode.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            nextEpisode.Visibility = !IsShortVideo && nextEpisode.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateControls()
        {
            UpdateSharedControls();
            play.IsEnabled = slider.IsEnabled = CanOperate && !(web != null && web.Settings);
            play.Visibility = play.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (dragging && !slider.IsEnabled)
                slider.ReleaseMouseCapture();
            UpdateSeekScope();
            UpdateEpisodeStepAccess();
            UpdatePlatformInteractionButton();
            var icon = state != null && state.Playing ? PauseIcon : PlayIcon;
            if (playIcon.Data != icon)
            {
                playIcon.Data = icon;
                System.Windows.Automation.AutomationProperties.SetName(play, icon == PauseIcon ? "暂停" : "播放");
            }
            string playbackLabel = state == null ? "" : state.Playing ? "播放中" : "已暂停";
            var text = IsShortVideo ? ShortPlaybackStatusText() : roomSyncStatus != null ? roomSyncStatus + " · 本机" + playbackLabel : playbackLabel;
            if (atEnd)
                text += !inRoom && state != null && state.NextSlot == 0 ? " · 已看完最后一集" : douyin != null ? " · 抖音视频已结束" : web == null ? " · 本地视频已结束" : " · B 站视频已结束";
            else if (state != null && source != null && state.PositionAt(PlaybackState.Now) + PersonalOffset < 0)
                text += " · 等待片头";
            if (offsetInvalid)
                text += " · 请输入 ±86400 内的秒数";
            if (subtitleError != null)
                text += " · " + subtitleError;
            // The native presenter draws above WPF while it loads the first frame.
            if (!IsShortVideo && duration == 0 && (web != null && !web.Settings && web.View.IsVisible || douyin != null))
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

        private string FormatTime(double seconds, bool showHours = false)
        {
            var format = showHours || duration >= 3600 ? @"h\:mm\:ss" : @"mm\:ss";
            var value = TimeSpan.FromSeconds(Math.Floor(seconds));
            if (value.TotalDays >= 1)
                return ((int)value.TotalHours).ToString(CultureInfo.InvariantCulture) + value.ToString(@"\:mm\:ss");
            return value.ToString(format, CultureInfo.InvariantCulture);
        }

        private void StartSeek(object sender, MouseButtonEventArgs args)
        {
            if (!slider.IsEnabled)
                return;
            dragging = slider.CaptureMouse();
            if (dragging)
                SetSeekPreview(args);
            args.Handled = true;
        }

        private void MoveSeek(object sender, MouseEventArgs args)
        {
            if (dragging && args.LeftButton == MouseButtonState.Pressed)
                SetSeekPreview(args);
        }

        private void FinishSeek(object sender, MouseButtonEventArgs args)
        {
            if (!dragging)
                return;
            SetSeekPreview(args);
            var position = slider.Value;
            ShowPlaybackControls();
            dragging = false;
            slider.ReleaseMouseCapture();
            if (slider.IsEnabled && CanOperate)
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
