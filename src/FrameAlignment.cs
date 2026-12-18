using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TwinPlay
{
    internal sealed class FrameAlignment
    {
        private readonly Window owner;
        private readonly RoomPlayer player;
        private readonly Action<AlignmentRequest> send;
        private readonly Action<Guid> cancel;
        private readonly Action<string, bool> feedback;
        private readonly Button open;
        private readonly TextBlock openReason;
        private bool inRoom;
        private bool guest;
        private AlignmentSource hostSource;
        private AlignmentDialog active;

        public FrameAlignment(Window owner, RoomPlayer player, Action<AlignmentRequest> send, Action<Guid> cancel,
            Action<string, bool> feedback)
        {
            this.owner = owner;
            this.player = player;
            this.send = send;
            this.cancel = cancel;
            this.feedback = feedback;
            open = (Button)owner.FindName("AlignFrames");
            openReason = (TextBlock)owner.FindName("AlignFramesReason");
            open.Click += delegate { Open(); };
            player.AlignmentChanged += LocalSourceChanged;
            UpdateButton();
        }

        public void EnterRoom(bool isGuest)
        {
            inRoom = true;
            guest = isGuest;
            UpdateButton();
        }

        public void SetHostSource(AlignmentSource source)
        {
            hostSource = source;
            ExpireIfChanged();
            UpdateButton();
        }

        public void LeaveRoom()
        {
            inRoom = guest = false;
            hostSource = null;
            if (active != null)
                active.Close();
            UpdateButton();
        }

        private void LocalSourceChanged()
        {
            ExpireIfChanged();
            UpdateButton();
        }

        private bool IsCurrent(AlignmentDialog dialog)
        {
            var state = player.AlignmentState;
            return guest && dialog.Request.Source.SameAs(hostSource) && dialog.Request.Source.Matches(state) &&
                dialog.Media.Identity.SameAs(player.AlignmentIdentity) && dialog.Media.Source.IsAvailable;
        }

        private void ExpireIfChanged()
        {
            if (active == null || IsCurrent(active))
                return;
            active.Close();
            feedback("当前集、片源或偏移已变更，本次对齐已结束。", false);
        }

        private void UpdateButton()
        {
            string reason = UnavailableReason();
            open.IsEnabled = reason == null;
            open.Visibility = open.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            openReason.Text = inRoom && guest && player.ManualOffsetUnavailable == null ? reason ?? "" : "";
            openReason.Visibility = openReason.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            open.ToolTip = reason ?? "用房主画面校准本机当前集的个人偏移。";
            AutomationProperties.SetHelpText(open, (string)open.ToolTip);
        }

        private string UnavailableReason()
        {
            if (!inRoom)
                return "加入房间后，客机可以与房主画面对照。";
            if (!guest)
                return "房主提供参考画面，客机可在自己的窗口发起对照。";
            var state = player.AlignmentState;
            var identity = player.AlignmentIdentity;
            var localReason = player.ManualOffsetUnavailable;
            if (localReason != null)
                return localReason;
            if (state == null || identity == null || identity.Id == Guid.Empty)
                return "请先打开本机当前集的视频。";
            if (hostSource == null || !hostSource.Matches(state) || hostSource.Id == Guid.Empty)
                return "暂时没有房主当前集的片源。房主打开视频后即可对照。";
            return null;
        }

        private void Open()
        {
            if (active != null)
            {
                active.Activate();
                return;
            }
            var reason = UnavailableReason();
            if (reason != null)
            {
                feedback(reason, true);
                return;
            }
            var media = player.GetAlignmentMedia();
            if (media == null)
            {
                feedback("请先打开本机当前集的视频。", true);
                return;
            }
            var request = new AlignmentRequest(Guid.NewGuid(), hostSource);
            var dialog = new AlignmentDialog(owner, media, request, Apply, Closed);
            active = dialog;
            RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                "GUEST_ALIGNMENT_OPEN id={0:N} slot={1} previous={2:F3} playing={3}",
                request.Id, request.Source.Slot, media.Offset, player.AlignmentState.Playing));
            dialog.Show();
            if (active == dialog)
                send(request);
        }

        private void Apply(AlignmentDialog dialog, double offset)
        {
            if (active != dialog || !IsCurrent(dialog))
            {
                ExpireIfChanged();
                return;
            }
            dialog.Close();
            if (player.TryApplyAlignment(dialog.Media, offset))
            {
                RoomLog.Write("GUEST_ALIGNMENT_APPLIED id=" + dialog.Request.Id.ToString("N") +
                    " offset=" + RoomPlayer.SignedOffset(offset));
                feedback("已应用个人偏移，正在跟随房间。", false);
            }
            else
                feedback("本机片源已改变，请重新对齐。", true);
        }

        private void Closed(AlignmentDialog dialog)
        {
            if (active != dialog)
                return;
            active = null;
            if (guest)
                cancel(dialog.Request.Id);
            RoomLog.Write("GUEST_ALIGNMENT_CLOSE id=" + dialog.Request.Id.ToString("N"));
        }

        public void Receive(ComparisonFrame frame)
        {
            if (active != null && active.Request.Id == frame.Request && IsCurrent(active))
                active.Receive(frame);
        }

        public void Receive(Guid request, AlignmentStatus status)
        {
            if (active != null && active.Request.Id == request && IsCurrent(active))
                active.Receive(status);
        }
    }
}
