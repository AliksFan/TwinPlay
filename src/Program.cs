using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

[assembly: AssemblyTitle("TwinPlay")]
[assembly: AssemblyProduct("TwinPlay")]
[assembly: AssemblyDescription("TwinPlay 本地和 B 站分集同步")]
[assembly: AssemblyVersion("0.4.0.0")]
[assembly: AssemblyFileVersion("0.4.0.0")]
[assembly: AssemblyInformationalVersion("0.4.0")]

namespace TwinPlay
{
    internal static class Program
    {
        [STAThread]
        public static void Main()
        {
            ViewerFocus.Install();
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            try
            {
                RoomLog.Write("APP_STARTUP");
                using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("TwinPlay.MainWindow.xaml"))
                {
                    var window = (Window)XamlReader.Load(xaml);
                    new WindowController(window);
                    app.Run(window);
                }
            }
            catch (Exception error)
            {
                RoomLog.Write("APP_ERROR " + error);
                MessageBox.Show("TwinPlay 遇到错误。详情已记录到 %LOCALAPPDATA%\\TwinPlay\\logs。",
                    "TwinPlay", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    internal sealed partial class WindowController
    {
        private static readonly Brush Muted = BrushFrom("#AFBAC4");
        private static readonly Brush Error = BrushFrom("#F2C4BE");
        private readonly Guid id = Guid.NewGuid();
        private readonly Window window;
        private readonly TextBox nickname;
        private readonly TextBox roomCodeInput;
        private readonly Button createRoom;
        private readonly Button joinRoom;
        private readonly Button cancelRoomAttempt;
        private readonly TextBlock feedback;
        private readonly RoomPlayer player;
        private readonly EpisodePanel episodes;
        private readonly FrameAlignment alignment;
        private readonly AlignmentCapture alignmentCapture;
        private readonly DispatcherTimer latencyTimer;
        private MemberRow[] memberRows = new MemberRow[0];
        private MemberLatency[] memberLatencies = new MemberLatency[0];
        private double lastLatencyUpdate;
        private HostSession host;
        private GuestSession guest;
        private Room solo;
        private Guid pendingPlaylistRequest;
        private Task cleanup;
        private string roomCode;
        private bool openingHost;
        private bool cancelOpeningHost;
        private bool guestReconnecting;
        private bool closing;
        private bool closeReady;
        private bool confirmingRoomExit;
        private PlaybackState playback;
        private bool startupShortPreloadAllowed;
        private bool startupWaitingForCinema;

        public WindowController(Window window)
        {
            this.window = window;
            webViewRuntime = WebViewRuntime.Current;
            nickname = Get<TextBox>("Nickname");
            roomCodeInput = Get<TextBox>("RoomCodeInput");
            createRoom = Get<Button>("CreateRoom");
            joinRoom = Get<Button>("JoinRoom");
            cancelRoomAttempt = Get<Button>("CancelRoomAttempt");
            feedback = Get<TextBlock>("Feedback");
            player = new RoomPlayer(window, RequestPlayback, ReportVideoEnd,
                entry => EditCinema(CinemaCommand.Select(entry), null));
            episodes = new EpisodePanel(window, RequestPlayback, SetEpisodeList, ShowFeedback, player.TrackShortcutMenu);
            episodes.RequireWebView = RequireWebView;
            episodes.GuideEdited += delegate { player.CompleteGuide(GuideTopic.Episodes); };
            player.EpisodeFullscreenChanging = episodes.PreserveFullscreenScroll;
            episodes.CurrentRowVisibilityChanged = player.SetEpisodePanelVisibility;
            player.EpisodeNameResolved += episodes.RefreshPlayableEpisodeNames;
            AttachViewingModes();
            AttachMemberPlayback();
            alignment = new FrameAlignment(window, player,
                request => { if (guest != null) guest.RequestAlignment(request); },
                request => { if (guest != null) guest.CancelAlignment(request); }, ShowFeedback);
            alignmentCapture = new AlignmentCapture(player);
            player.AlignmentChanged += delegate
            {
                if (host != null && player.AlignmentIdentity != null)
                    host.SetAlignmentSource(player.AlignmentIdentity);
            };
            latencyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            latencyTimer.Tick += delegate { UpdateLatencyLabels(); };
            window.Closed += delegate { closing = true; latencyTimer.Stop(); };
            AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
            AutomationProperties.SetLiveSetting(Get<TextBlock>("RoomFeedbackText"), AutomationLiveSetting.Polite);
            AutomationProperties.SetLiveSetting(Get<TextBlock>("RoomState"), AutomationLiveSetting.Polite);

            nickname.Text = Environment.MachineName;
            roomCodeInput.KeyDown += JoinOnEnter;
            createRoom.Click += async delegate { await OpenHost(); };
            joinRoom.Click += delegate { JoinRoom(); };
            cancelRoomAttempt.Click += async delegate
            {
                if (openingHost && !cancelOpeningHost)
                {
                    cancelOpeningHost = true;
                    createRoom.Content = "正在取消…";
                    cancelRoomAttempt.Visibility = Visibility.Collapsed;
                    ShowRoomFeedback("已取消创建房间。");
                }
                else if (guest != null && solo != null)
                {
                    joinRoom.Content = "正在取消…";
                    await ExitCurrentRoom("已取消加入房间。");
                }
            };
            AttachRoomPresentation();
            AttachPlatformAccounts();
            AttachWebViewRuntime();
            Get<Button>("CopyRoomCode").Click += delegate { CopyRoomCode(); };
            Get<ItemsControl>("Members").AddHandler(Button.ClickEvent, new RoutedEventHandler(OnMemberAction));
            window.Closing += OnWindowClosing;
            var resume = episodes.LoadSoloResume();
            var initial = resume == null ? null : new PlaybackState(0, false, resume.Position, PlaybackState.Now,
                resume.Slot, 0, 0, false, resume.Slot);
            solo = new Room(id, Environment.MachineName, episodes.Playlist, initial);
            var restart = Get<Button>("RestartSoloEpisode");
            var resumedSource = resume == null ? null : episodes.SourceAt(resume.Slot);
            if (resume != null && resume.Position > 0 && resumedSource != null && resumedSource.IsAvailable)
            {
                restart.Visibility = Visibility.Visible;
                restart.ToolTip = "已恢复至 " + TimeSpan.FromSeconds(Math.Min(resume.Position, int.MaxValue)).ToString(@"hh\:mm\:ss");
            }
            restart.Click += delegate
            {
                if (solo != null && playback != null)
                    RequestPlayback(PlaybackAction.Seek, 0, playback.EpisodeRun);
            };
            player.SetRoomAccess(false, true);
            episodes.SetRoomAccess(false, true);
            UpdateViewingAccess(true);
            window.Loaded += delegate
            {
                player.ShowCinema();
                var startupSource = episodes.SourceAt(solo.Playback.Slot);
                startupWaitingForCinema = playback == null && startupSource != null && startupSource.IsAvailable;
                if (startupWaitingForCinema)
                    player.StartupCinemaSettled = ReleaseStartupShortPreload;
                RoomLog.Write("APP_WINDOW_LOADED waitingForCinema=" + startupWaitingForCinema);
                // A persisted source can start decoding as soon as the initial state is applied.
                if (playback == null)
                    SetPlaybackState(solo.Playback);
                if (!startupWaitingForCinema)
                    ReleaseStartupShortPreload("no-cinema");
            };
        }

        partial void OnStartupShortPreloadAllowed();

        private void ReleaseStartupShortPreload(string reason)
        {
            if (closing || startupShortPreloadAllowed)
                return;
            startupShortPreloadAllowed = true;
            startupWaitingForCinema = false;
            player.StartupCinemaSettled = null;
            RoomLog.Write("STARTUP_SHORT_PRELOAD_ALLOWED reason=" + reason);
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!closing)
                    OnStartupShortPreloadAllowed();
            }));
        }

        private T Get<T>(string name) where T : FrameworkElement
        {
            return (T)window.FindName(name);
        }

        private static Brush BrushFrom(string color)
        {
            var brush = (Brush)new BrushConverter().ConvertFromString(color);
            brush.Freeze();
            return brush;
        }

        internal static void UseDarkTitleBar(IntPtr handle)
        {
            if (SystemParameters.HighContrast)
                return;
            int enabled = 1;
            if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

        private void JoinOnEnter(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Enter && joinRoom.IsEnabled && joinRoom.IsVisible)
            {
                args.Handled = true;
                JoinRoom();
            }
        }

        private bool CanStartRoom
        {
            get { return solo != null && guest == null && cleanup == null && !openingHost; }
        }

        private bool ReadNickname(out string name)
        {
            try { name = Member.ValidateName(nickname.Text); return true; }
            catch (ArgumentException error)
            {
                ShowRoomFeedback(error.Message, true);
                nickname.Focus();
                name = null;
                return false;
            }
        }

        private async Task OpenHost()
        {
            string name;
            if (!CanStartRoom || !ReadNickname(out name))
                return;
            bool defaultControl = Get<CheckBox>("CreateDefaultControl").IsChecked == true;
            openingHost = true;
            cancelOpeningHost = false;
            SetFormEnabled(false);
            ShowRoomFeedback("正在获取房间号…");
            HostSession opened = null;
            RelayHostTransport relay = null;
            DirectRoomHost direct = null;
            try
            {
                relay = await Task.Run(() =>
                {
                    direct = DirectRoomHost.TryOpen();
                    try
                    {
                        return RelayHostTransport.OpenWithRoomCode(stream =>
                        {
                            var session = Volatile.Read(ref opened);
                            if (session == null)
                                stream.Dispose();
                            else
                                session.AcceptRelay(stream);
                        }, status => Dispatch(() =>
                        {
                            if (opened != null && host == opened)
                                SetRoomConnectionState(status);
                        }), () => direct == null ? new byte[0] : direct.Describe(), new WanRoomHost(stream =>
                        {
                            var session = Volatile.Read(ref opened);
                            if (session == null)
                                stream.Dispose();
                            else
                                session.AcceptWan(stream);
                        }));
                    }
                    catch
                    {
                        if (direct != null)
                            direct.Dispose();
                        throw;
                    }
                });
            }
            catch (Exception error)
            {
                if (!Network.IsConnectionError(error))
                    throw;
                RoomLog.Write("HOST_RELAY_START_FAILED " + error.GetType().Name);
                if (!closing && !cancelOpeningHost)
                {
                    var failure = error as RelayTransportException;
                    ShowRoomFeedback(failure == null ? "暂时无法获取房间号，请检查网络后重试。" : failure.Message, true);
                }
            }
            try
            {
                if (relay == null)
                    return;
                if (closing || cancelOpeningHost)
                {
                    await Task.Run(() =>
                    {
                        relay.Dispose();
                        if (direct != null)
                            direct.Dispose();
                    });
                }
                else
                    Volatile.Write(ref opened, StartHost(name, relay, direct, defaultControl));
            }
            finally
            {
                openingHost = false;
                if (!closing && host == null)
                    SetFormEnabled(true);
            }
        }

        private HostSession StartHost(string name, RelayHostTransport relay, DirectRoomHost direct, bool defaultControl)
        {
            var inherited = solo.CreateHostedCopy(name, defaultControl, player.SnapshotForSolo());
            var session = new HostSession(null, id, name, episodes.Playlist, solo.Playback,
                (sender, members) => Dispatch(() => { if (host == sender) ShowMembers(members, true); }),
                (sender, state) => Dispatch(() => { if (host == sender) SetPlaybackState(state); }),
                (sender, latencies) => Dispatch(() => { if (host == sender) SetLatencies(latencies); }),
                (sender, job) => Dispatch(() => { if (host == sender) alignmentCapture.Run(sender, job); }), relay, direct,
                chatReceived: (sender, entry) => Dispatch(() => { if (host == sender) player.Chat.Receive(new[] { entry }); }),
                shortReservationsChanged: (sender, snapshot) => Dispatch(() =>
                {
                    if (host == sender)
                        ReceiveShortReservations(snapshot);
                }), memberPlaybackChanged: (sender, snapshot) => Dispatch(() =>
                {
                    if (host == sender)
                        memberPlayback = snapshot;
                }), inheritedViewing: inherited);
            host = session;
            Get<CheckBox>("CreateDefaultControl").IsChecked = false;
            player.Chat.Bind(id, session.SendChat, ChatAccess.Ready);
            roomCode = relay.RoomCode;
            EnterRoom(true, true);
            UpdateLatencyLabels(1);
            if (player.AlignmentIdentity != null)
                session.SetAlignmentSource(player.AlignmentIdentity);
            return session;
        }

        private void JoinRoom()
        {
            string name;
            if (!CanStartRoom || !ReadNickname(out name))
                return;
            var codes = RoomInvitation.FindCodes(roomCodeInput.Text);
            if (codes.Length != 1)
            {
                ShowRoomFeedback(codes.Length == 0 ? "请输入 8 位房间号，或粘贴一条房间邀请。" : "");
                if (codes.Length > 1)
                    RevealInviteChoices();
                return;
            }
            roomCode = codes[0];
            roomCodeInput.Text = roomCode;
            guest = new GuestSession(null, null, Guid.NewGuid(), name,
                (session, playlist, members, state) => Dispatch(() =>
                {
                    if (guest == session)
                        CompleteGuestAdmission(playlist, members, state);
                }), (session, members) => Dispatch(() =>
                {
                    if (guest == session && solo == null)
                        ShowMembers(members, false);
                }), (session, state) => Dispatch(() =>
                {
                    if (guest == session && solo == null)
                        SetPlaybackState(state);
                }), (session, latencies) => Dispatch(() => { if (guest == session) SetLatencies(latencies); }),
                (session, reason) => Dispatch(async () =>
                {
                    if (guest == session)
                        await ExitCurrentRoom(reason, reason != "房主已结束房间。", guestFinished: true);
                }), (session, frame) => Dispatch(() => { if (guest == session) alignment.Receive(frame); }),
                (session, source) => Dispatch(() => { if (guest == session) alignment.SetHostSource(source); }),
                (session, request, status) => Dispatch(() => { if (guest == session) alignment.Receive(request, status); }),
                (session, request, playlist) => Dispatch(() =>
                {
                    if (guest == session && pendingPlaylistRequest == request)
                        FinishPlaylistCopy(playlist);
                }), reconnecting: session => Dispatch(() =>
                {
                    if (guest == session && solo == null)
                        ShowGuestReconnecting();
                }), roomCode: roomCode,
                chatAvailable: (session, available) => Dispatch(() =>
                {
                    if (guest == session)
                        player.Chat.SetAccess(available ? ChatAccess.Ready : ChatAccess.Legacy);
                }), chatReceived: (session, entries) => Dispatch(() =>
                {
                    if (guest == session)
                        player.Chat.Receive(entries);
                }), shortResult: (session, token, result) => Dispatch(() =>
                {
                    if (guest == session)
                        ReceiveShortResult(token, result);
                }), cinemaEditReceived: (session, token, result, entryId) => Dispatch(() =>
                {
                    if (guest == session)
                        ReceiveCinemaResult(token, result, entryId);
                }), shortReservationsChanged: (session, snapshot) => Dispatch(() =>
                {
                    if (guest == session && solo == null)
                        ReceiveShortReservations(snapshot);
                }), memberPlaybackChanged: (session, snapshot) => Dispatch(() =>
                {
                    if (guest == session && solo == null && !guestReconnecting)
                        memberPlayback = snapshot;
                }));
            SetFormEnabled(false);
            ShowRoomFeedback("正在查找房间并连接房主…");
            guest.Start();
        }

        private void CompleteGuestAdmission(EpisodePlaylist playlist, Member[] members, PlaybackState state)
        {
            if (playlist != null)
            {
                player.Chat.Bind(guest.Id, guest.SendChat, ChatAccess.Connecting);
                EnterRoom(false, members.First(member => member.Id == guest.Id).CanControlPlayback);
                if (state.Viewing == null || state.Viewing.Mode == RoomMode.Free)
                {
                    personalPlayhead = null;
                    episodes.ApplyJoinedPlaylist(playlist);
                    RoomLog.Write("GUEST_PLAYLIST_APPLIED length=" + playlist.Length);
                }
            }
            else
            {
                guestReconnecting = false;
                memberLatencies = new MemberLatency[0];
                lastLatencyUpdate = PlaybackState.Now;
                waitingForRoomAlignment = true;
                UpdateRoomConnectionPresentation("已重连 · 正在同步进度");
            }
            SetPlaybackState(state, joining: true);
            ShowMembers(members, false);
            guest.UpdatePlaylist(episodes.Playlist);
        }

        private void ShowGuestReconnecting()
        {
            guestReconnecting = true;
            waitingForRoomAlignment = false;
            ResetMemberPlayback();
            ResetShortReservations();
            ClearCinemaRequests();
            CancelShortFlight();
            player.Chat.SetAccess(ChatAccess.Reconnecting);
            player.SetRoomAccess(true, false);
            episodes.SetRoomAccess(true, false, reconnecting: true);
            UpdateViewingAccess(false);
            alignment.SetHostSource(null);
            SetPlaylistRequest(Guid.Empty);
            var self = Array.Find(memberRows, row => row.Id == guest.Id);
            if (self != null)
                self.SetConnection(self.Path, true, self.RelayAttemptsExhausted);
            UpdateLatencyLabels();
            UpdateRoomConnectionPresentation("本机继续播放，暂未跟随");
        }

        private void Dispatch(Action callback)
        {
            window.Dispatcher.BeginInvoke(callback);
        }

        private void SetFormEnabled(bool enabled)
        {
            nickname.IsEnabled = enabled;
            roomCodeInput.IsEnabled = enabled;
            createRoom.IsEnabled = enabled;
            joinRoom.IsEnabled = enabled;
            var creationOptions = Get<CheckBox>("CreateDefaultControl");
            creationOptions.IsEnabled = enabled;
            creationOptions.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            bool creating = !enabled && openingHost;
            bool joining = !enabled && guest != null;
            createRoom.Visibility = joining ? Visibility.Collapsed : Visibility.Visible;
            joinRoom.Visibility = creating ? Visibility.Collapsed : Visibility.Visible;
            createRoom.Content = creating ? "创建中…" : "创建房间";
            joinRoom.Content = joining ? "连接中…" : "加入房间";
            if (creating || joining)
            {
                Grid.SetColumn(cancelRoomAttempt, creating ? 2 : 0);
                cancelRoomAttempt.Content = creating ? "取消创建" : "取消连接";
            }
            cancelRoomAttempt.Visibility = creating || joining ? Visibility.Visible : Visibility.Collapsed;
        }

        private void EnterRoom(bool asHost, bool canControl)
        {
            runtimePlaybackScope++;
            SuspendSoloForRoom(asHost);
            Get<Button>("RestartSoloEpisode").Visibility = Visibility.Collapsed;
            player.SetRoomAccess(true, canControl, asHost);
            episodes.SetRoomAccess(true, canControl);
            viewingCanControl = canControl;
            UpdateViewingModeControls();
            alignment.EnterRoom(!asHost);
            lastLatencyUpdate = PlaybackState.Now;
            latencyTimer.Start();
            ResetMemberPlayback();
            playbackHealthTimer.Start();
            SetRoomConnectionState(asHost ? "房间开放中" : "已加入房间");
            Get<TextBox>("RoomCode").Text = roomCode;
            cancelRoomAttempt.Visibility = Visibility.Collapsed;
            SetRoomRouteDetails(false);
            Get<StackPanel>("HostModeSettings").Visibility = Visibility.Collapsed;
            UpdateRoomConnectionPresentation();
            episodes.UpdateRoomPanel();
            ShowRoomFeedback("");
        }

        private void SetRoomConnectionState(string state)
        {
            var label = Get<TextBlock>("RoomState");
            if (label.Text == state)
                return;
            label.Text = state;
            RaiseFeedbackEvent(label, state);
        }

        private void ShowMembers(Member[] members, bool asHost)
        {
            var self = asHost ? id : guest.Id;
            memberLatencies = memberLatencies.Where(latency => members.Any(member => member.Id == latency.Id)).ToArray();
            var rows = members.Select(member =>
            {
                var row = Array.Find(memberRows, old => old.Id == member.Id &&
                    old.Name == member.Name && old.CanControl == member.CanControlPlayback);
                if (row == null)
                    row = new MemberRow(member, self, asHost);
                row.SetConnection(member.Path, member.IsReconnecting || guestReconnecting && member.Id == self,
                    member.RelayAttemptsExhausted);
                row.SetPlaylist(member, self, IsFreeViewing);
                row.SetCopyPending(guestReconnecting || pendingPlaylistRequest != Guid.Empty);
                row.SetRouteDetails(roomRouteDetails);
                return row;
            }).ToArray();
            if (asHost && rows.Any(row => row.CanChangePermission && row.CanControl &&
                memberRows.Any(previous => previous.Id == row.Id && !previous.CanControl)))
                player.CompleteGuide(GuideTopic.Permission);
            if (!rows.SequenceEqual(memberRows))
            {
                memberRows = rows;
                Get<ItemsControl>("Members").ItemsSource = memberRows;
            }
            UpdateLatencyLabels();
            UpdateFreeRoomSourcePrompt(rosterReceived: true);
            bool canControl = !guestReconnecting && members.First(member => member.Id == self).CanControlPlayback;
            player.SetRoomAccess(true, canControl, asHost);
            episodes.SetRoomAccess(true, canControl);
            UpdateViewingAccess(canControl);
        }

        private void SetLatencies(MemberLatency[] latencies)
        {
            memberLatencies = latencies;
            lastLatencyUpdate = PlaybackState.Now;
            UpdateLatencyLabels();
        }

        private void UpdateLatencyLabels()
        {
            bool waiting = PlaybackState.Now - lastLatencyUpdate >= Network.LatencyWaitSeconds;
            foreach (var row in memberRows)
            {
                if (row.IsHost)
                    continue;
                var sample = Array.Find(memberLatencies, latency => latency.Id == row.Id);
                row.SetLatency(waiting || row.IsReconnecting ? MemberLatency.Waiting : sample == null ? MemberLatency.Measuring : sample.Milliseconds);
            }
            UpdateLatencyLabels(memberRows.Length);
        }

        private void UpdateLatencyLabels(int count)
        {
            string summary = count == 0 ? "房间" : count + " 人";
            var label = Get<TextBlock>("RoomSummary");
            if (label.Text == summary)
                return;
            label.Text = summary;
            UpdateRoomMemberLabel(count);
        }

        private void RequestPlayback(PlaybackAction action, double value, long episodeRun)
        {
            if (solo != null)
            {
                if (solo.ApplyPlayback(id, action, value, episodeRun))
                {
                    if (action == PlaybackAction.Play || action == PlaybackAction.Seek || action == PlaybackAction.SeekRelative ||
                        solo.Playback.EpisodeRun != episodeRun)
                        Get<Button>("RestartSoloEpisode").Visibility = Visibility.Collapsed;
                    RoomLog.Write("SOLO_PLAYBACK " + action + " " + solo.Playback);
                    SetPlaybackState(solo.Playback);
                }
            }
            else if (host != null)
                host.RequestPlayback(action, value, episodeRun);
            else if (guest != null && !guestReconnecting)
                guest.RequestPlayback(action, value, episodeRun);
        }

        private void SetPlaybackState(PlaybackState state, bool joining = false, bool holdFrame = false)
        {
            bool replacedStartup = startupWaitingForCinema &&
                (solo == null || state.Viewing != null && state.Viewing.Mode == RoomMode.ShortVideo);
            PrepareShortPresentation(state.Viewing, joining);
            playback = state;
            episodes.SetState(state);
            ApplyRoomViewing(state.Viewing);
            player.SetState(state, ViewingSource(), joining: joining, holdFrame: holdFrame,
                soloCurrentRemoved: episodes.SoloCurrentWasRemoved);
            UpdateFreeRoomSourcePrompt();
            ApplyShortReservationPlayback();
            if (replacedStartup)
                ReleaseStartupShortPreload("foreground-changed");
        }

        private void SetEpisodeList(EpisodePlaylist playlist, bool reopen, int soloDestination)
        {
            if (solo != null)
            {
                solo.UpdatePlaylist(id, playlist);
                if (soloDestination != 0)
                    solo.MoveSoloEpisode(soloDestination);
                playback = solo.Playback;
                episodes.SetState(playback);
            }
            else if (host != null)
                host.UpdatePlaylist(playlist);
            else if (guest != null)
            {
                if (!guestReconnecting)
                    guest.UpdatePlaylist(playlist);
            }
            else
                return;
            if (IsFreeViewing)
                player.SetState(playback, ViewingSource(), reopen, soloCurrentRemoved: episodes.SoloCurrentWasRemoved);
            if (pendingPlaylistRequest != Guid.Empty)
            {
                SetPlaylistRequest(Guid.Empty);
                ShowRoomFeedback("你已编辑本机分集表，已取消这次同步。");
            }
        }

        private void ReportVideoEnd(long timeline)
        {
            var shortState = ActiveShort;
            if (shortState != null)
            {
                if (playback.Timeline != timeline)
                    return;
                if (solo != null)
                {
                    if (solo.ReportShortEnd(id, shortState.Selection, playback.EpisodeRun, timeline))
                        SetPlaybackState(solo.Playback);
                }
                else if (host != null)
                    host.ReportShortEnd(shortState.Selection, playback.EpisodeRun, timeline);
                else if (guest != null && !guestReconnecting)
                    guest.ReportShortEnd(shortState.Selection, playback.EpisodeRun, timeline);
                return;
            }
            if (solo != null)
            {
                if (solo.ReportVideoEnd(id, timeline))
                    SetPlaybackState(solo.Playback);
                else if (timeline == solo.Playback.Timeline)
                {
                    RequestPlayback(PlaybackAction.Pause, 0, solo.Playback.EpisodeRun);
                    if (solo.Playback.NextSlot == 0)
                        player.ShowSoloCompletion();
                }
            }
            else if (host != null)
                host.ReportVideoEnd(timeline);
            else if (guest != null && !guestReconnecting)
                guest.ReportVideoEnd(timeline);
        }

        private void OnMemberAction(object sender, RoutedEventArgs args)
        {
            // The ItemsControl can retarget Source when the click leaves its item template.
            var button = args.OriginalSource as Button;
            var row = button == null ? null : button.DataContext as MemberRow;
            if (row == null || !memberRows.Contains(row))
                return;
            if (AutomationProperties.GetAutomationId(button) == "MemberMore" && row.ActionVisibility == Visibility.Visible)
                OpenMemberMenu(button, row);
        }

        private void OpenMemberMenu(Button button, MemberRow row)
        {
            var menu = NewRoomMenu(button);
            if (host != null && row.CanChangePermission)
            {
                var permission = new MenuItem { Header = row.PermissionAction };
                AutomationProperties.SetAutomationId(permission, "MemberPermission");
                AutomationProperties.SetName(permission, row.PermissionLabel);
                permission.Click += delegate
                {
                    if (host != null && memberRows.Contains(row))
                        host.SetPlaybackPermission(row.Id, !row.CanControl);
                };
                menu.Items.Add(permission);
            }
            if (row.CanCopyPlaylist)
            {
                var copy = new MenuItem { Header = "用他的分集替换我的", IsEnabled = row.CopyEnabled,
                    ToolTip = "同步对方可共享的 B 站分集，原表保存在历史。" };
                AutomationProperties.SetAutomationId(copy, "MemberCopyPlaylist");
                AutomationProperties.SetName(copy, "用 " + row.Name + " 的分集替换我的");
                copy.Click += delegate { if (memberRows.Contains(row)) CopyMemberPlaylist(row.Id); };
                menu.Items.Add(copy);
            }
            menu.IsOpen = true;
        }

        private async void CopyMemberPlaylist(Guid donor)
        {
            if (pendingPlaylistRequest != Guid.Empty || solo != null || guestReconnecting || !IsFreeViewing)
                return;
            if (host != null)
            {
                FinishPlaylistCopy(host.CopyPlaylist(donor));
                return;
            }
            var session = guest;
            if (session == null)
                return;
            var request = Guid.NewGuid();
            SetPlaylistRequest(request);
            ShowRoomFeedback("正在取得分集表…");
            session.RequestPlaylist(request, donor);
            await Task.Delay(TimeSpan.FromSeconds(6));
            if (guest == session && pendingPlaylistRequest == request)
            {
                SetPlaylistRequest(Guid.Empty);
                ShowRoomFeedback("同步分集表超时，请重试。", true);
                RoomLog.Write("PLAYLIST_COPY_TIMEOUT");
            }
        }

        private void SetPlaylistRequest(Guid request)
        {
            pendingPlaylistRequest = request;
            foreach (var row in memberRows)
                row.SetCopyPending(guestReconnecting || request != Guid.Empty);
        }

        private void FinishPlaylistCopy(EpisodePlaylist playlist)
        {
            SetPlaylistRequest(Guid.Empty);
            if (playlist == null)
            {
                ShowRoomFeedback("对方已离房，或分集表已没有可同步的 B 站来源。", true);
                RoomLog.Write("PLAYLIST_COPY_UNAVAILABLE");
                return;
            }
            episodes.UseSharedPlaylist(playlist);
            ShowRoomFeedback("");
            RoomLog.Write("PLAYLIST_COPIED length=" + playlist.Length + " currentSlot=" + playback.Slot +
                " current=" + playlist.At(playback.Slot).IsShareable);
        }

        private void ShowFeedback(string message, bool error = false)
        {
            player.ShowRoomFeedback(message, error ? Error : Muted);
            RaiseFeedbackEvent(Get<TextBlock>("RoomFeedbackText"), message);
        }

        private void ShowRoomFeedback(string message, bool error = false)
        {
            feedback.Foreground = error ? Error : Muted;
            feedback.Text = message ?? "";
            episodes.UpdateRoomPanel();
            RaiseFeedbackEvent(feedback, feedback.Text);
        }

        private static void RaiseFeedbackEvent(TextBlock target, string message)
        {
            if (message.Length == 0)
                return;
            var peer = UIElementAutomationPeer.CreatePeerForElement(target);
            if (peer != null)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private void CopyRoomCode()
        {
            try
            {
                Clipboard.SetText(roomCode);
                player.CompleteGuide(GuideTopic.Invite);
                ShowRoomFeedback("已复制房间号。");
            }
            catch (ExternalException) { ShowRoomFeedback("复制失败。可选中房间号后按 Ctrl+C。", true); }
        }

        private Task ExitCurrentRoom(string message = null, bool error = false, bool guestFinished = false)
        {
            if (cleanup != null)
                return cleanup;
            var oldHost = host;
            var oldGuest = guest;
            if (oldHost == null && oldGuest == null)
                return Task.CompletedTask;
            host = null;
            guest = null;
            if (solo == null)
            {
                runtimePlaybackScope++;
                ResetShortReservations();
                player.Chat.Clear();
                ClearCinemaRequests();
                CancelShortFlight();
            }
            bool continuePlayback = guestFinished && guestReconnecting && error;
            guestReconnecting = false;
            waitingForRoomAlignment = false;
            UpdateRoomConnectionPresentation();
            cancelRoomAttempt.Visibility = Visibility.Collapsed;
            SetPlaylistRequest(Guid.Empty);

            if (!closing && solo == null)
            {
                episodes.InvalidatePickers();
                ShowRoomFeedback(oldHost != null ? "正在结束房间…" : "正在退出房间…");
            }
            var disconnect = guestFinished ? Task.CompletedTask : Task.Run(() =>
            {
                if (oldHost != null)
                    oldHost.End();
                if (oldGuest != null)
                    oldGuest.Exit();
            });
            cleanup = FinishRoomExit(disconnect, message ?? (oldHost != null ? "房间已结束。" : "你已退出房间。"), error, continuePlayback);
            return cleanup;
        }

        private async Task FinishRoomExit(Task disconnect, string message, bool error, bool continuePlayback)
        {
            try
            {
                if (solo == null && !closing)
                {
                    var local = continuePlayback ? player.SnapshotForSolo() : playback.PausedAt(await player.PauseAtDisplayedPosition());
                    bool continuingFree = IsFreeViewing && suspendedSolo.Playback.Viewing.Mode == RoomMode.Free;
                    alignment.LeaveRoom();
                    episodes.SetRoomAccess(false, true);
                    episodes.RestoreSoloCinema();
                    player.SetRoomAccess(false, true);
                    solo = suspendedSolo;
                    suspendedSolo = null;
                    solo.RestoreSolo(episodes.Playlist, playback, continuingFree ? local : null);
                    viewingCanControl = true;
                    SetPlaybackState(solo.Playback, holdFrame: continuingFree && !continuePlayback);
                    RoomLog.Write("SOLO_PLAYBACK leave " + solo.Playback);
                    latencyTimer.Stop();
                    playbackHealthTimer.Stop();
                    ResetMemberPlayback();
                    memberRows = new MemberRow[0];
                    memberLatencies = new MemberLatency[0];
                    Get<ItemsControl>("Members").ItemsSource = null;
                    UpdateLatencyLabels(0);
                    episodes.UpdateRoomPanel();
                }

                // Let the caller assign cleanup even when there is no transport work left.
                await Task.Yield();
                await disconnect;
                if (!closing)
                {
                    SetFormEnabled(true);
                    ShowRoomFeedback(message, error);
                    if (!episodes.IsRoomPanelOpen)
                        ShowFeedback(message, error);
                }
            }
            finally { cleanup = null; }
        }

        private bool ConfirmRoomExit(bool closePlayer)
        {
            if (confirmingRoomExit)
                return false;

            bool asHost = host != null;
            var action = asHost ? "解散房间" : "退出房间";
            var title = action + (closePlayer ? "并关闭播放器？" : "？");
            var content = new StackPanel { Margin = new Thickness(20), Resources = window.Resources };
            content.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold });
            if (asHost)
                content.Children.Add(new TextBlock
                {
                    Text = "其他成员将退出房间。", Margin = new Thickness(0, 8, 0, 0), Foreground = Muted
                });
            var actions = new StackPanel
            {
                Margin = new Thickness(0, 18, 0, 0), Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var cancel = new Button { Content = "取消", IsCancel = true, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            var confirm = new Button { Content = action, Foreground = Error };
            AutomationProperties.SetAutomationId(cancel, "CancelRoomExit");
            AutomationProperties.SetAutomationId(confirm, "ConfirmRoomExit");
            actions.Children.Add(cancel);
            actions.Children.Add(confirm);
            content.Children.Add(actions);
            var dialog = new Window
            {
                Owner = window, Title = title, Content = content, Width = 360, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                Background = window.Background, Foreground = window.Foreground, FontFamily = window.FontFamily, FontSize = window.FontSize
            };
            confirm.Click += delegate { dialog.DialogResult = true; };
            dialog.SourceInitialized += delegate { UseDarkTitleBar(new WindowInteropHelper(dialog).Handle); };
            confirmingRoomExit = true;
            try { return dialog.ShowDialog() == true; }
            finally { confirmingRoomExit = false; }
        }

        private void SaveSoloProgress()
        {
            if (solo != null && playback != null && IsFreeViewing)
                episodes.SaveSoloResume(playback.Slot, player.SoloResumePosition());
        }

        private async void OnWindowClosing(object sender, CancelEventArgs args)
        {
            if (!closing && solo != null)
                SaveSoloProgress();
            if (closeReady || (!closing && host == null && guest == null && cleanup == null))
                return;
            args.Cancel = true;
            if (closing || confirmingRoomExit ||
                ((host != null || guest != null) && !ConfirmRoomExit(closePlayer: true)))
                return;
            closing = true;
            await ExitCurrentRoom();
            closeReady = true;
            Dispatch(window.Close);
        }

        public sealed partial class MemberRow : INotifyPropertyChanged
        {
            private EpisodeReference freeSource;
            private bool canSharePlaylist;
            public Guid Id { get; private set; }
            public bool IsHost { get; private set; }
            public bool CanControl { get; private set; }
            public string Name { get; private set; }
            public string Detail { get; private set; }
            public bool IsReconnecting { get; private set; }
            internal RoomPath Path { get; private set; }
            internal bool RelayAttemptsExhausted { get; private set; }
            public string Connection { get; private set; }
            public string RouteOutcome { get { return RelayAttemptsExhausted ? "已尝试 2 次，继续使用 ECS" : ""; } }
            public Visibility ConnectionVisibility { get { return Path == RoomPath.Unknown ? Visibility.Collapsed : Visibility.Visible; } }
            public Visibility RouteOutcomeVisibility { get { return RelayAttemptsExhausted ? Visibility.Visible : Visibility.Collapsed; } }
            public Visibility RouteVisibility { get; private set; }
            public string Latency { get; private set; }
            public Visibility LatencyVisibility { get { return IsHost ? Visibility.Collapsed : Visibility.Visible; } }
            public string PermissionAction { get; private set; }
            public string PermissionLabel { get; private set; }
            public bool CanChangePermission { get; private set; }
            public string MoreLabel { get { return "更多操作 · " + Name; } }
            public string SourceLabel { get; private set; }
            internal bool HasCurrentSource { get { return freeSource.Kind != EpisodeKind.Missing; } }
            internal bool CanCopyPlaylist { get; private set; }
            public Visibility ActionVisibility { get { return CanChangePermission || CanCopyPlaylist ? Visibility.Visible : Visibility.Collapsed; } }
            public bool CopyEnabled { get; private set; }
            public event PropertyChangedEventHandler PropertyChanged;

            internal MemberRow(Member member, Guid self, bool asHost)
            {
                Id = member.Id;
                IsHost = member.IsHost;
                CanControl = member.CanControlPlayback;
                Name = member.Name;
                Latency = "";
                Detail = member.IsHost ? "房主" : member.CanControlPlayback ? "可控制" : "跟随观看";
                if (member.Id == self)
                    Detail += " · 你";
                CanChangePermission = asHost && !member.IsHost;
                RouteVisibility = Visibility.Collapsed;
                PermissionAction = CanControl ? "收回控制" : "授予控制";
                PermissionLabel = PermissionAction + " · " + Name;
            }

            internal void SetConnection(RoomPath path, bool waiting, bool relayAttemptsExhausted)
            {
                if (Path == path && IsReconnecting == waiting && RelayAttemptsExhausted == relayAttemptsExhausted)
                    return;
                Path = path;
                IsReconnecting = waiting;
                RelayAttemptsExhausted = relayAttemptsExhausted;
                switch (path)
                {
                    case RoomPath.Host: Connection = "房主本机"; break;
                    case RoomPath.Loopback: Connection = "同机"; break;
                    case RoomPath.Lan: Connection = "局域网"; break;
                    case RoomPath.Radmin: Connection = "Radmin"; break;
                    case RoomPath.Relay: Connection = "云中转"; break;
                    case RoomPath.Wan: Connection = "公网直连"; break;
                    default: Connection = ""; break;
                }
                if (waiting)
                    Connection += " · 重连中";
                Notify("Connection");
                Notify("RouteOutcome");
                Notify("ConnectionVisibility");
                Notify("RouteOutcomeVisibility");
                NotifyPlaybackStatus();
            }

            internal void SetRouteDetails(bool visible)
            {
                var value = visible ? Visibility.Visible : Visibility.Collapsed;
                if (RouteVisibility == value)
                    return;
                RouteVisibility = value;
                Notify("RouteVisibility");
            }

            internal void SetPlaylist(Member member, Guid self, bool allowCopy)
            {
                freeSource = member.CurrentSource;
                canSharePlaylist = member.Id != self && !member.IsReconnecting && member.CanSharePlaylist;
                SetPlaylistCopyVisibility(allowCopy);
            }

            internal void SetPlaylistCopyVisibility(bool allowed)
            {
                bool value = allowed && canSharePlaylist;
                if (CanCopyPlaylist == value)
                    return;
                CanCopyPlaylist = value;
                Notify("ActionVisibility");
            }

            internal void SetSourceLabel(string sharedSource)
            {
                string label = health == PlaybackHealth.Idle || health == PlaybackHealth.Missing ? "" :
                    sharedSource ?? (HasCurrentSource ? freeSource.Label : "");
                if (SourceLabel == label)
                    return;
                SourceLabel = label;
                Notify("SourceLabel");
            }

            internal void SetCopyPending(bool pending)
            {
                if (CopyEnabled == !pending)
                    return;
                CopyEnabled = !pending;
                Notify("CopyEnabled");
            }

            internal void SetLatency(int milliseconds)
            {
                string label = milliseconds.ToString(CultureInfo.InvariantCulture) + " ms";
                if (milliseconds == MemberLatency.Measuring)
                    label = "测量中";
                else if (milliseconds == MemberLatency.Waiting)
                    label = "等待回应";
                if (Latency == label)
                    return;
                Latency = label;
                Notify("Latency");
            }

            private void Notify(string property)
            {
                var changed = PropertyChanged;
                if (changed != null)
                    changed(this, new PropertyChangedEventArgs(property));
            }
        }
    }
}
