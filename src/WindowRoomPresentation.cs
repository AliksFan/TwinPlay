using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Shapes;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private static readonly System.Windows.Media.Brush RoomWarning = BrushFrom("#F4CA83");
        private bool roomRouteDetails;
        private bool waitingForRoomAlignment;

        private void AttachRoomPresentation()
        {
            Get<Button>("ShowMembers").Click += delegate { OpenRoomMembers(); };
            Get<Button>("RoomManage").Click += delegate { OpenRoomManagement(); };
            AutomationProperties.SetLiveSetting(Get<TextBlock>("RoomConnectionNoticeText"), AutomationLiveSetting.Polite);
            roomCodeInput.TextChanged += delegate { UpdateRoomInviteChoices(); };
            DataObject.AddPastingHandler(roomCodeInput, NormalizePastedRoomCode);
            AttachRoomSetupLayout();
            Get<Button>("HomeWatchSolo").Click += delegate { episodes.OpenEpisodePanel(); };
            Get<Button>("HomeCreateRoom").Click += delegate { OpenRoomSetup(create: true); };
            Get<Button>("HomeJoinRoom").Click += delegate { OpenRoomSetup(create: false); };
            Get<Grid>("RoomSetupPanel").IsVisibleChanged += delegate
            {
                if (!Get<Grid>("RoomSetupPanel").IsVisible)
                    MarkRoomSetupTarget(null, null);
            };
        }

        private void OpenRoomSetup(bool create)
        {
            episodes.OpenRoomPanel(keepOpen: true);
            var label = Get<TextBlock>(create ? "RoomNicknameLabel" : "RoomCodeLabel");
            MarkRoomSetupTarget(label, create ? createRoom : joinRoom);
            var editor = create ? nickname : roomCodeInput;
            window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (editor.IsVisible)
                    editor.BringIntoView();
            }));
        }

        private void MarkRoomSetupTarget(TextBlock label, Button action)
        {
            var accent = (System.Windows.Media.Brush)window.FindResource("CinemaAccent");
            foreach (var field in new[] { Get<TextBlock>("RoomNicknameLabel"), Get<TextBlock>("RoomCodeLabel") })
            {
                if (field == label)
                    field.Foreground = accent;
                else
                    field.ClearValue(TextBlock.ForegroundProperty);
            }
            foreach (var button in new[] { createRoom, joinRoom })
            {
                if (button == action)
                    button.Background = button.BorderBrush = accent;
                else
                {
                    button.ClearValue(Control.BackgroundProperty);
                    button.ClearValue(Control.BorderBrushProperty);
                }
            }
        }

        private void AttachRoomSetupLayout()
        {
            const double compactBelowHeight = 420;
            var labels = new[] { Get<TextBlock>("RoomNicknameLabel"), Get<TextBlock>("RoomCodeLabel") };
            var codeField = Get<DockPanel>("RoomCodeField");
            var codeChoices = Get<ScrollViewer>("RoomInviteChoicesScroll");
            bool compact = false;
            window.SizeChanged += delegate(object sender, SizeChangedEventArgs args)
            {
                bool useCompactLayout = args.NewSize.Height < compactBelowHeight;
                if (compact == useCompactLayout)
                    return;
                compact = useCompactLayout;
                codeChoices.MaxHeight = compact ? 30 : 82;
                RevealInviteChoices();
                // Keep both editors in the initial viewport when the room actions are pinned below it.
                foreach (var label in labels)
                {
                    DockPanel.SetDock(label, compact ? Dock.Left : Dock.Top);
                    label.Width = compact ? 64 : double.NaN;
                    label.Margin = compact ? new Thickness(0, 0, 8, 0) : new Thickness(0, 1, 0, 4);
                    label.VerticalAlignment = compact ? VerticalAlignment.Center : VerticalAlignment.Stretch;
                }
                codeField.Margin = new Thickness(0, compact ? 6 : 8, 0, 0);
                if (compact)
                    nickname.MinHeight = roomCodeInput.MinHeight = 32;
                else
                {
                    nickname.ClearValue(FrameworkElement.MinHeightProperty);
                    roomCodeInput.ClearValue(FrameworkElement.MinHeightProperty);
                }
            };
        }

        private void OpenRoomMembers()
        {
            var target = firstAlertedMember;
            episodes.OpenRoomPanel(target != null);
            if (target == null)
            {
                return;
            }

            var items = Get<ItemsControl>("Members");
            items.UpdateLayout();
            var card = items.ItemContainerGenerator.ContainerFromItem(target) as FrameworkElement;
            if (card != null)
                card.BringIntoView();
        }

        private ContextMenu NewRoomMenu(Button button)
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            player.TrackShortcutMenu(menu);
            menu.Closed += delegate { if (button.ContextMenu == menu) button.ContextMenu = null; };
            button.ContextMenu = menu;
            return menu;
        }

        private void OpenRoomManagement()
        {
            var menu = NewRoomMenu(Get<Button>("RoomManage"));
            var routes = new MenuItem { Header = roomRouteDetails ? "收起线路详情" : "查看线路详情" };
            AutomationProperties.SetAutomationId(routes, "RoomRouteDetails");
            routes.Click += delegate { SetRoomRouteDetails(!roomRouteDetails); };
            menu.Items.Add(routes);
            var leave = new MenuItem { Header = host != null ? "解散房间" : "退出房间", Foreground = Error };
            AutomationProperties.SetAutomationId(leave, "ExitRoom");
            leave.Click += async delegate
            {
                menu.IsOpen = false;
                if ((host != null || guest != null) && ConfirmRoomExit(closePlayer: false))
                    await ExitCurrentRoom();
            };
            menu.Items.Add(leave);
            menu.IsOpen = true;
        }

        private void SetRoomRouteDetails(bool visible)
        {
            roomRouteDetails = visible;
            UpdateRoomRouteVisibility();
            foreach (var row in memberRows)
                row.SetRouteDetails(visible);
        }

        private void UpdateRoomRouteVisibility()
        {
            Get<StackPanel>("RoomRouteSummary").Visibility = roomRouteDetails ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("RoomState").Visibility = roomRouteDetails || guestReconnecting || waitingForRoomAlignment
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateRoomConnectionPresentation(string notice = "")
        {
            bool warning = guestReconnecting || waitingForRoomAlignment;
            player.SetRoomSyncStatus(guestReconnecting ? "暂未跟随" : waitingForRoomAlignment ? "正在恢复进度" : null);
            var dot = Get<Ellipse>("RoomConnectionDot");
            dot.Fill = warning ? RoomWarning : host != null || guest != null
                ? (System.Windows.Media.Brush)window.FindResource("CinemaAccent") : Muted;
            Get<Button>("ShowMembers").ToolTip = warning ? notice : "房间";
            var label = Get<TextBlock>("RoomConnectionNoticeText");
            if (label.Text != notice)
            {
                label.Text = notice;
                RaiseFeedbackEvent(label, notice);
            }
            Get<Border>("RoomConnectionNotice").Visibility = warning ? Visibility.Visible : Visibility.Collapsed;
            if (warning)
                SetRoomConnectionState(notice);
            Get<TextBlock>("RoomState").Foreground = warning ? RoomWarning : Muted;
            UpdateRoomRouteVisibility();
            UpdateRoomMemberLabel(memberRows.Length);
        }

        private void UpdateReconnectAlignment(PlaybackHealth health, double now)
        {
            if (!waitingForRoomAlignment)
                return;

            if (health != PlaybackHealth.Following && health != PlaybackHealth.WaitingForOffset)
            {
                var status = health == PlaybackHealth.Missing ? "本机缺片" :
                    health == PlaybackHealth.Failed ? "本机打开失败" :
                    health == PlaybackHealth.Finished ? "已播完" : "正在同步进度";
                var notice = "已重连 · " + status;
                if (Get<TextBlock>("RoomConnectionNoticeText").Text != notice)
                    UpdateRoomConnectionPresentation(notice);
                return;
            }

            waitingForRoomAlignment = false;
            SetRoomConnectionState("已加入房间");
            UpdateRoomConnectionPresentation();
            var position = TimeSpan.FromSeconds(Math.Floor(playback.PositionAt(now)));
            var clock = position.TotalHours >= 1 ? ((int)position.TotalHours) + position.ToString(@"\:mm\:ss") :
                position.ToString(@"mm\:ss");
            var state = health == PlaybackHealth.WaitingForOffset ? "本机等待片头" :
                playback.Playing ? "播放中" : "已暂停";
            var feedback = "已跟上 · " + clock + " " + state;
            ShowFeedback(feedback);
            RoomLog.Write("GUEST_PLAYBACK_RESYNC " + clock + " " + state);
        }

        private void NormalizePastedRoomCode(object sender, DataObjectPastingEventArgs args)
        {
            var pasted = args.DataObject.GetData(DataFormats.UnicodeText) as string;
            if (pasted == null)
                return;
            var next = roomCodeInput.Text.Remove(roomCodeInput.SelectionStart, roomCodeInput.SelectionLength)
                .Insert(roomCodeInput.SelectionStart, pasted);
            var codes = RoomInvitation.FindCodes(next);
            if (codes.Length != 1)
                return;
            args.DataObject = new DataObject(DataFormats.UnicodeText, codes[0]);
            args.FormatToApply = DataFormats.UnicodeText;
            roomCodeInput.SelectAll();
        }

        private void UpdateRoomInviteChoices()
        {
            var choices = Get<WrapPanel>("RoomInviteChoices");
            choices.Children.Clear();
            var codes = RoomInvitation.FindCodes(roomCodeInput.Text);
            Get<StackPanel>("RoomInvitePicker").Visibility = codes.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (codes.Length < 2)
                return;
            ShowRoomFeedback("");
            foreach (var code in codes)
            {
                var button = new Button { Content = code, FontSize = 13, Margin = new Thickness(0, 2, 4, 0),
                    MinHeight = 28, MinWidth = 0, Padding = new Thickness(8, 0, 8, 0) };
                AutomationProperties.SetAutomationId(button, "ChooseRoomCode");
                button.Click += delegate
                {
                    roomCodeInput.Text = code;
                    ShowRoomFeedback("");
                };
                choices.Children.Add(button);
            }
            RevealInviteChoices();
        }

        private void RevealInviteChoices()
        {
            var picker = Get<StackPanel>("RoomInvitePicker");
            if (picker.Visibility != Visibility.Visible)
                return;
            window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (picker.IsVisible)
                    Get<ScrollViewer>("RoomSetup").ScrollToBottom();
            }));
        }
    }
}
