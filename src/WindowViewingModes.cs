using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private readonly Dictionary<Guid, Action<CinemaResult, long>> cinemaRequests = new Dictionary<Guid, Action<CinemaResult, long>>();
        private RoomViewingState roomViewing;
        private bool viewingCanControl;
        private bool updatingModeChoices;

        private bool IsFreeViewing { get { return roomViewing == null || roomViewing.Mode == RoomMode.Free; } }

        private void AttachViewingModes()
        {
            episodes.AttachCinema(EditCinema, () => player.SetState(playback, ViewingSource()));
            Get<RadioButton>("RoomFreeMode").Checked += delegate { ChangeRoomMode(RoomMode.Free); };
            Get<RadioButton>("RoomCinemaMode").Checked += delegate { ChangeRoomMode(RoomMode.Cinema); };
            Get<RadioButton>("RoomShortMode").Checked += delegate { ChangeRoomMode(RoomMode.ShortVideo); };
            AttachShortVideos();
        }

        private RoomSettings ReadNewRoomSettings()
        {
            var mode = Get<RadioButton>("CreateShortMode").IsChecked == true ? RoomMode.ShortVideo :
                Get<RadioButton>("CreateCinemaMode").IsChecked == true ? RoomMode.Cinema : RoomMode.Free;
            return new RoomSettings(mode, Get<CheckBox>("CreateDefaultControl").IsChecked == true);
        }

        private void ChangeRoomMode(RoomMode mode)
        {
            if (updatingModeChoices || host == null || roomViewing == null)
                return;
            if (!host.SetRoomMode(mode, mode == RoomMode.Cinema ? episodes.CaptureCinemaSeed() : null))
                UpdateViewingModeControls();
        }

        private void ApplyRoomViewing(RoomViewingState next)
        {
            var previous = roomViewing;
            RoomMode previousMode = previous == null ? RoomMode.Free : previous.Mode;
            roomViewing = next;
            if (previousMode != (next == null ? RoomMode.Free : next.Mode))
            {
                SetPlaylistRequest(Guid.Empty);
                foreach (var row in memberRows)
                    row.SetPlaylistCopyVisibility(IsFreeViewing);
            }
            UpdateViewingModeControls();
            ApplyShortViewing(previous);
        }

        private void UpdateViewingAccess(bool canControl)
        {
            bool lostControl = viewingCanControl && !canControl;
            viewingCanControl = canControl;
            UpdateViewingModeControls();
            if (!CanLeadShort)
                CancelUnpublishedShort();
            else
                ConsiderAutomaticShort();
            if (lostControl)
                WithdrawShortPick();
            ConsiderShortReservation();
        }

        private void UpdateViewingModeControls()
        {
            bool inRoom = roomViewing != null;
            var mode = inRoom ? roomViewing.Mode : RoomMode.Free;
            Get<StackPanel>("HostModeSettings").Visibility = host != null ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("RoomModeLabel").Visibility = host == null ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("RoomModeLabel").Text = mode == RoomMode.Cinema ? "放映厅" : mode == RoomMode.ShortVideo ? "短视频" : "自由同看";
            Get<TextBlock>("RoomDefaultControl").Text = inRoom && roomViewing.DefaultCanControl ?
                "新成员默认有控制权" : "新成员默认跟随观看";
            updatingModeChoices = true;
            try
            {
                Get<RadioButton>("RoomFreeMode").IsChecked = mode == RoomMode.Free;
                Get<RadioButton>("RoomCinemaMode").IsChecked = mode == RoomMode.Cinema;
                Get<RadioButton>("RoomShortMode").IsChecked = mode == RoomMode.ShortVideo;
                var active = ActiveShort;
                Get<RadioButton>("ShortLoop").IsChecked = active != null && active.EndBehavior == ShortEndBehavior.Loop;
                Get<RadioButton>("ShortAutoNext").IsChecked = active != null && active.EndBehavior == ShortEndBehavior.AutoAdvance;
            }
            finally { updatingModeChoices = false; }
            Get<StackPanel>("ShortEndingOptions").Visibility = mode == RoomMode.ShortVideo ? Visibility.Visible : Visibility.Collapsed;
            UpdateShortControls();
        }

        private EpisodeSource ViewingSource()
        {
            if (ActiveShort != null)
                return ResolveShortBilibili();
            if (roomViewing != null && roomViewing.Mode == RoomMode.Cinema && roomViewing.CurrentCinemaEntryId == 0)
                return null;
            return episodes.SourceAt(playback.Slot);
        }

        private async void EditCinema(CinemaCommand command, Action<CinemaResult, long> completed)
        {
            if (!viewingCanControl || roomViewing == null || roomViewing.Mode != RoomMode.Cinema)
                return;
            if (host != null)
            {
                long entryId;
                var result = host.EditCinema(command, out entryId);
                CompleteCinemaEdit(result, entryId, completed);
                return;
            }
            var session = guest;
            if (session == null || guestReconnecting)
                return;
            var token = Guid.NewGuid();
            cinemaRequests.Add(token, completed);
            if (!session.EditCinema(token, command))
            {
                cinemaRequests.Remove(token);
                episodes.ShowCinemaFeedback("当前连接无法编辑共享分集表。", true);
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(8));
            if (guest == session && cinemaRequests.Remove(token))
                episodes.ShowCinemaFeedback("尚未收到编辑结果，请核对共享分集表。", true);
        }

        private void ReceiveCinemaResult(Guid token, CinemaResult result, long entryId)
        {
            Action<CinemaResult, long> completed;
            if (!cinemaRequests.TryGetValue(token, out completed))
                return;
            cinemaRequests.Remove(token);
            CompleteCinemaEdit(result, entryId, completed);
        }

        private void CompleteCinemaEdit(CinemaResult result, long entryId, Action<CinemaResult, long> completed)
        {
            switch (result)
            {
                case CinemaResult.Applied:
                    if (completed != null)
                        completed(result, entryId);
                    break;
                case CinemaResult.NeedsConfirmation:
                    episodes.ShowCinemaFeedback("该集已成为当前集，请重新选择后确认删除。", true);
                    break;
                case CinemaResult.Stale:
                    episodes.ShowCinemaFeedback("共享分集表已变化，请核对条目后重试。", true);
                    break;
                case CinemaResult.Forbidden:
                    episodes.ShowCinemaFeedback("你当前没有共享分集表的编辑权限。", true);
                    break;
                default:
                    episodes.ShowCinemaFeedback("当前无法完成这项分集操作。", true);
                    break;
            }
        }

        private void ClearCinemaRequests()
        {
            cinemaRequests.Clear();
        }
    }
}
