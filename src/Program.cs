using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

[assembly: AssemblyTitle("TwinPlay")]
[assembly: AssemblyProduct("TwinPlay")]
[assembly: AssemblyDescription("TwinPlay 本地和 B 站分集同步试用版")]
[assembly: AssemblyVersion("0.1.0.29")]
[assembly: AssemblyFileVersion("0.1.0.29")]
[assembly: AssemblyInformationalVersion("0.1.0-preview.29")]

namespace TwinPlay
{
    internal static class Program
    {
        [STAThread]
        public static void Main()
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            try
            {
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

    internal sealed class WindowController
    {
        private static readonly Brush Muted = BrushFrom("#AFBAC4");
        private static readonly Brush Error = BrushFrom("#F2C4BE");
        private readonly Guid id = Guid.NewGuid();
        private readonly Window window;
        private readonly RadioButton hostMode;
        private readonly RadioButton joinMode;
        private readonly TextBox nickname;
        private readonly TextBox address;
        private readonly Button submit;
        private readonly Button exit;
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
        private IPAddress roomAddress;
        private bool closing;
        private bool closeReady;
        private bool confirmingRoomExit;
        private PlaybackState playback;

        public WindowController(Window window)
        {
            this.window = window;
            hostMode = Get<RadioButton>("HostMode");
            joinMode = Get<RadioButton>("JoinMode");
            nickname = Get<TextBox>("Nickname");
            address = Get<TextBox>("HostAddress");
            submit = Get<Button>("Submit");
            exit = Get<Button>("ExitRoom");
            feedback = Get<TextBlock>("Feedback");
            player = new RoomPlayer(window, RequestPlayback, ReportVideoEnd);
            episodes = new EpisodePanel(window, RequestPlayback, SetEpisodeList, ShowFeedback);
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
            window.Closed += delegate { latencyTimer.Stop(); };
            AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
            AutomationProperties.SetLiveSetting(Get<TextBlock>("RoomFeedbackText"), AutomationLiveSetting.Polite);

            nickname.Text = Environment.MachineName;
            hostMode.Checked += delegate { UpdateSetup(); ShowRoomFeedback(""); };
            joinMode.Checked += delegate { UpdateSetup(); ShowRoomFeedback(""); };
            nickname.KeyDown += SubmitOnEnter;
            address.KeyDown += SubmitOnEnter;
            submit.Click += delegate { OpenOrJoin(); };
            exit.Click += async delegate
            {
                if ((host != null || guest != null) && ConfirmRoomExit(closePlayer: false))
                    await ExitCurrentRoom();
            };
            BilibiliAccount.Initialize(window, Get<Button>("RoomLogin"), Get<TextBlock>("RoomLoginValue"),
                manage => player.LoginBilibili(manageAccount: manage), player.CaptureBilibiliAccountRefresh, player.ShowBilibiliIdentity);
            Get<Button>("CopyAddress").Click += delegate { CopyAddress(); };
            Get<ItemsControl>("Members").AddHandler(Button.ClickEvent, new RoutedEventHandler(OnMemberAction));
            window.Closing += OnWindowClosing;
            Get<Button>("ShowMembers").Click += delegate
            {
                if (solo != null && episodes.IsRoomPanelOpen)
                    RefreshAddress();
            };
            solo = new Room(id, Environment.MachineName, episodes.Playlist);
            player.SetRoomAccess(false, true);
            episodes.SetRoomAccess(false, true);
            window.Loaded += delegate
            {
                player.ShowCinema();
                // A persisted source can start decoding as soon as the initial state is applied.
                if (playback == null)
                    SetPlaybackState(solo.Playback);
            };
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

        private IPAddress RefreshAddress()
        {
            var local = Network.LocalRadminAddress();
            ((Run)window.FindName("LocalAddress")).Text = local == null ? "未检测到" : local.ToString();
            Get<TextBlock>("NetworkHint").Text = local == null ? "请在 Radmin VPN 中上线，加入双方约定的私网，再试一次。" :
                "双方加入同一个 Radmin 私网后，客机填写房主的地址即可加入。";
            return local;
        }

        private void UpdateSetup()
        {
            bool joining = joinMode.IsChecked == true;
            Get<StackPanel>("JoinFields").Visibility = joining ? Visibility.Visible : Visibility.Collapsed;
            submit.Content = joining ? "加入房间" : "开房";
        }

        private void SubmitOnEnter(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Enter && submit.IsEnabled && submit.IsVisible)
            {
                args.Handled = true;
                OpenOrJoin();
            }
        }

        private void OpenOrJoin()
        {
            if (solo == null || guest != null || cleanup != null)
                return;

            string name;
            try { name = Member.ValidateName(nickname.Text); }
            catch (ArgumentException error) { ShowRoomFeedback(error.Message, true); nickname.Focus(); return; }

            var local = RefreshAddress();
            if (local == null)
            {
                ShowRoomFeedback("请先连接 Radmin VPN。", true);
                return;
            }

            if (joinMode.IsChecked != true)
            {
                try
                {
                    roomAddress = local;
                    host = new HostSession(local, id, name, episodes.Playlist, solo.Playback,
                        (session, members) => Dispatch(() => { if (host == session) ShowMembers(members, true); }),
                        (session, state) => Dispatch(() => { if (host == session) SetPlaybackState(state); }),
                        (session, latencies) => Dispatch(() => { if (host == session) SetLatencies(latencies); }),
                        (session, job) => Dispatch(() => { if (host == session) alignmentCapture.Run(session, job); }));
                    EnterRoom(true, true);
                    UpdateLatencyLabels(1);
                    if (player.AlignmentIdentity != null)
                        host.SetAlignmentSource(player.AlignmentIdentity);
                }
                catch (SocketException error)
                {
                    RoomLog.Write("HOST_START_FAILED " + error.SocketErrorCode);
                    string message = error.SocketErrorCode == SocketError.AddressAlreadyInUse ||
                                     error.SocketErrorCode == SocketError.AccessDenied ?
                        "无法监听 TCP " + Network.Port + "。请检查是否已开房，或端口被占用。" :
                        "无法在本机 Radmin 地址上开房。确认 Radmin 已上线后重试。";
                    ShowRoomFeedback(message, true);
                }
                return;
            }

            try { roomAddress = Network.ParseHostAddress(address.Text); }
            catch (ArgumentException error) { ShowRoomFeedback(error.Message, true); address.Focus(); return; }
            try
            {
                guest = new GuestSession(local, roomAddress, id, name,
                    (session, playlist, members, state) => Dispatch(() =>
                    {
                        if (guest == session && solo != null)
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
                    }));
            }
            catch (SocketException error)
            {
                RoomLog.Write("GUEST_START_FAILED " + error.SocketErrorCode);
                ShowRoomFeedback("无法连接房主。请检查 Radmin VPN 后重试。", true);
                return;
            }
            SetFormEnabled(false);
            submit.Content = "连接中…";
            ShowRoomFeedback("正在连接房主 " + roomAddress + "…");
            guest.Start();
        }

        private void CompleteGuestAdmission(EpisodePlaylist playlist, Member[] members, PlaybackState state)
        {
            episodes.ApplyJoinedPlaylist(playlist);
            RoomLog.Write("GUEST_PLAYLIST_APPLIED length=" + playlist.Length);
            EnterRoom(false, members.First(member => member.Id == id).CanControlPlayback);
            ShowMembers(members, false);
            SetPlaybackState(state, joining: true);
        }

        private void Dispatch(Action callback)
        {
            window.Dispatcher.BeginInvoke(callback);
        }

        private void SetFormEnabled(bool enabled)
        {
            hostMode.IsEnabled = enabled;
            joinMode.IsEnabled = enabled;
            nickname.IsEnabled = enabled;
            address.IsEnabled = enabled;
            submit.IsEnabled = enabled;
        }

        private void EnterRoom(bool asHost, bool canControl)
        {
            solo = null;
            player.SetRoomAccess(true, canControl);
            episodes.SetRoomAccess(true, canControl);
            alignment.EnterRoom(!asHost);
            lastLatencyUpdate = PlaybackState.Now;
            latencyTimer.Start();
            Get<TextBlock>("RoomState").Text = asHost ? "房间开放中" : "已加入房间";
            Get<TextBox>("RoomAddress").Text = roomAddress.ToString();
            exit.Content = asHost ? "解散房间" : "退出房间";
            exit.IsEnabled = true;
            episodes.UpdateRoomPanel();
            ShowRoomFeedback("");
            if (episodes.IsRoomPanelOpen)
                Get<Button>("CloseSidebar").Focus();
        }

        private void ShowMembers(Member[] members, bool asHost)
        {
            memberLatencies = memberLatencies.Where(latency => members.Any(member => member.Id == latency.Id)).ToArray();
            var rows = members.Select(member =>
            {
                var row = Array.Find(memberRows, old => old.Id == member.Id &&
                    old.Name == member.Name && old.CanControl == member.CanControlPlayback);
                if (row == null)
                    row = new MemberRow(member, id, asHost);
                row.SetPlaylist(member, id);
                row.SetCopyPending(pendingPlaylistRequest != Guid.Empty);
                return row;
            }).ToArray();
            if (!rows.SequenceEqual(memberRows))
            {
                memberRows = rows;
                Get<ItemsControl>("Members").ItemsSource = memberRows;
            }
            UpdateLatencyLabels();
            bool canControl = members.First(member => member.Id == id).CanControlPlayback;
            player.SetRoomAccess(true, canControl);
            episodes.SetRoomAccess(true, canControl);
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
                row.SetLatency(waiting ? MemberLatency.Waiting : sample == null ? MemberLatency.Measuring : sample.Milliseconds);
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
            var button = Get<Button>("ShowMembers");
            AutomationProperties.SetName(button, count == 0 ? summary : "房间成员，" + summary);
        }

        private void RequestPlayback(PlaybackAction action, double value, long episodeRun)
        {
            if (solo != null)
            {
                if (solo.ApplyPlayback(id, action, value, episodeRun))
                {
                    RoomLog.Write("SOLO_PLAYBACK " + action + " " + solo.Playback);
                    SetPlaybackState(solo.Playback);
                }
            }
            else if (host != null)
                host.RequestPlayback(action, value, episodeRun);
            else if (guest != null)
                guest.RequestPlayback(action, value, episodeRun);
        }

        private void SetPlaybackState(PlaybackState state, bool joining = false, bool holdFrame = false)
        {
            playback = state;
            episodes.SetState(state);
            player.SetState(state, episodes.SourceAt(state.Slot), joining: joining, holdFrame: holdFrame);
        }

        private void SetEpisodeList(EpisodePlaylist playlist, bool reopen)
        {
            if (solo != null)
            {
                solo.UpdatePlaylist(id, playlist);
                playback = solo.Playback;
                episodes.SetState(playback);
            }
            else if (host != null)
                host.UpdatePlaylist(playlist);
            else if (guest != null)
                guest.UpdatePlaylist(playlist);
            else
                return;
            player.SetState(playback, episodes.SourceAt(playback.Slot), reopen);
            if (pendingPlaylistRequest != Guid.Empty)
            {
                SetPlaylistRequest(Guid.Empty);
                ShowRoomFeedback("你已编辑本机分集表，已取消这次同步。");
            }
        }

        private void ReportVideoEnd(long timeline)
        {
            if (solo != null)
            {
                if (solo.ReportVideoEnd(id, timeline))
                    SetPlaybackState(solo.Playback);
                else if (timeline == solo.Playback.Timeline)
                    RequestPlayback(PlaybackAction.Pause, 0, solo.Playback.EpisodeRun);
            }
            else if (host != null)
                host.ReportVideoEnd(timeline);
            else if (guest != null)
                guest.ReportVideoEnd(timeline);
        }

        private void OnMemberAction(object sender, RoutedEventArgs args)
        {
            // The ItemsControl can retarget Source when the click leaves its item template.
            var button = args.OriginalSource as Button;
            var row = button == null ? null : button.DataContext as MemberRow;
            if (row == null || !memberRows.Contains(row))
                return;
            var action = AutomationProperties.GetAutomationId(button);
            if (action == "MemberMore" && host != null && row.PermissionVisibility == Visibility.Visible)
                OpenMemberMenu(button, row);
            if (action == "MemberCopyPlaylist" && row.CopyVisibility == Visibility.Visible)
                CopyMemberPlaylist(row.Id);
        }

        private void OpenMemberMenu(Button button, MemberRow row)
        {
            var menu = new ContextMenu
            {
                PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                Background = BrushFrom("#191E21"), Foreground = window.Foreground
            };
            var permission = new MenuItem { Header = row.PermissionAction };
            AutomationProperties.SetAutomationId(permission, "MemberPermission");
            AutomationProperties.SetName(permission, row.PermissionLabel);
            permission.Click += delegate
            {
                menu.IsOpen = false;
                if (host != null && memberRows.Contains(row))
                    host.SetPlaybackPermission(row.Id, !row.CanControl);
            };
            menu.Items.Add(permission);
            menu.Closed += delegate { if (button.ContextMenu == menu) button.ContextMenu = null; };
            button.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private async void CopyMemberPlaylist(Guid donor)
        {
            if (pendingPlaylistRequest != Guid.Empty || solo != null)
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
                row.SetCopyPending(request != Guid.Empty);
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
            ShowRoomFeedback("已同步 " + playlist.Length + " 格到本机分集表。");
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
            feedback.Text = message;
            RaiseFeedbackEvent(feedback, message);
        }

        private static void RaiseFeedbackEvent(TextBlock target, string message)
        {
            if (message.Length == 0)
                return;
            var peer = UIElementAutomationPeer.CreatePeerForElement(target);
            if (peer != null)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private void CopyAddress()
        {
            try { Clipboard.SetText(roomAddress.ToString()); ShowRoomFeedback("已复制房主地址。"); }
            catch (ExternalException) { ShowRoomFeedback("复制失败。可选中房主地址后按 Ctrl+C。", true); }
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
            SetPlaylistRequest(Guid.Empty);

            if (!closing && solo == null)
            {
                episodes.InvalidatePickers();
                exit.IsEnabled = false;
                ShowRoomFeedback(oldHost != null ? "正在结束房间…" : "正在退出房间…");
            }
            var disconnect = guestFinished ? Task.CompletedTask : Task.Run(() =>
            {
                if (oldHost != null)
                    oldHost.End();
                if (oldGuest != null)
                    oldGuest.Exit();
            });
            cleanup = FinishRoomExit(disconnect, message ?? (oldHost != null ? "房间已结束。" : "你已退出房间。"), error);
            return cleanup;
        }

        private async Task FinishRoomExit(Task disconnect, string message, bool error)
        {
            try
            {
                if (solo == null && !closing)
                {
                    double position = await player.PauseAtDisplayedPosition();
                    alignment.LeaveRoom();
                    episodes.SetRoomAccess(false, true);
                    player.SetRoomAccess(false, true);
                    solo = new Room(id, Environment.MachineName, episodes.Playlist, playback.PausedAt(position));
                    SetPlaybackState(solo.Playback, holdFrame: true);
                    RoomLog.Write("SOLO_PLAYBACK leave " + solo.Playback);
                    latencyTimer.Stop();
                    memberRows = new MemberRow[0];
                    memberLatencies = new MemberLatency[0];
                    Get<ItemsControl>("Members").ItemsSource = null;
                    UpdateLatencyLabels(0);
                    episodes.UpdateRoomPanel();
                    if (episodes.IsRoomPanelOpen)
                        Get<Button>("CloseSidebar").Focus();
                }

                // Let the caller assign cleanup even when there is no transport work left.
                await Task.Yield();
                await disconnect;
                if (!closing)
                {
                    SetFormEnabled(true);
                    UpdateSetup();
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
            dialog.Loaded += delegate { cancel.Focus(); };
            confirmingRoomExit = true;
            try { return dialog.ShowDialog() == true; }
            finally { confirmingRoomExit = false; }
        }

        private async void OnWindowClosing(object sender, CancelEventArgs args)
        {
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

        public sealed class MemberRow : INotifyPropertyChanged
        {
            public Guid Id { get; private set; }
            public bool IsHost { get; private set; }
            public bool CanControl { get; private set; }
            public string Name { get; private set; }
            public string Detail { get; private set; }
            public string Latency { get; private set; }
            public Visibility LatencyVisibility { get { return IsHost ? Visibility.Collapsed : Visibility.Visible; } }
            public string PermissionAction { get; private set; }
            public string PermissionLabel { get; private set; }
            public Visibility PermissionVisibility { get; private set; }
            public string MoreLabel { get { return "更多操作 · " + Name; } }
            public string SourceLabel { get; private set; }
            public string CopyLabel { get { return "同步分集表 · " + Name; } }
            public Visibility CopyVisibility { get; private set; }
            public bool CopyEnabled { get; private set; }
            public event PropertyChangedEventHandler PropertyChanged;

            internal MemberRow(Member member, Guid self, bool asHost)
            {
                Id = member.Id;
                IsHost = member.IsHost;
                CanControl = member.CanControlPlayback;
                Name = member.Name;
                Latency = "";
                Detail = member.IsHost ? "房主" : member.CanControlPlayback ? "可控制播放" : "跟随观看";
                if (member.Id == self)
                    Detail += " · 你";
                PermissionVisibility = asHost && !member.IsHost ? Visibility.Visible : Visibility.Collapsed;
                PermissionAction = CanControl ? "收回控制" : "授予控制";
                PermissionLabel = PermissionAction + " · " + Name;
            }

            internal void SetPlaylist(Member member, Guid self)
            {
                var source = member.CurrentSource.Label;
                if (SourceLabel != source)
                {
                    SourceLabel = source;
                    Notify("SourceLabel");
                }

                var visibility = member.Id != self && member.CanSharePlaylist ? Visibility.Visible : Visibility.Collapsed;
                if (CopyVisibility != visibility)
                {
                    CopyVisibility = visibility;
                    Notify("CopyVisibility");
                }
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
