using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private DispatcherTimer playbackHealthTimer;
        private PlaybackHealthSnapshot memberPlayback;
        private PlaybackHealth lastReportedHealth;
        private PlaybackHealthKey lastReportedKey;
        private double nextPlaybackReport;
        private readonly Dictionary<Guid, MemberAlarm> playbackAlarms = new Dictionary<Guid, MemberAlarm>();
        private PlaybackHealthKey alarmWork;
        private double noticeAfter, noticeUntil;
        private int alertedCount;
        private MemberRow firstAlertedMember;

        private sealed class MemberAlarm
        {
            public PlaybackHealth Health;
            public double LoadStarted;
            public bool Announced;
        }

        private void AttachMemberPlayback()
        {
            playbackHealthTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            playbackHealthTimer.Tick += delegate { UpdateMemberPlayback(); };
            window.Closed += delegate { playbackHealthTimer.Stop(); };
            AutomationProperties.SetLiveSetting(Get<TextBlock>("MemberPlaybackNoticeText"), AutomationLiveSetting.Polite);
        }

        private void ResetMemberPlayback()
        {
            memberPlayback = null;
            lastReportedHealth = PlaybackHealth.Unknown;
            nextPlaybackReport = 0;
            ClearPlaybackAlarms();
        }

        private void ClearPlaybackAlarms()
        {
            playbackAlarms.Clear();
            noticeAfter = noticeUntil = 0;
            Get<Border>("MemberPlaybackNotice").Visibility = Visibility.Collapsed;
            SetPlaybackBadge(null, 0);
        }

        private void UpdateMemberPlayback()
        {
            if (playback == null || solo != null || host == null && guest == null)
                return;
            double now = PlaybackState.Now;
            var self = host != null ? id : guest.Id;
            var key = PlaybackHealthKey.From(playback);
            bool waitingForFreeSource = FreeRoomWaitingForSource;
            string sharedSource = SharedPlaybackSource();
            var local = guestReconnecting ? PlaybackHealth.Unknown : player.LocalPlaybackHealth(now);
            if (waitingForFreeSource && local == PlaybackHealth.Missing)
                local = PlaybackHealth.Idle;
            UpdateReconnectAlignment(local, now);
            if (local != PlaybackHealth.Unknown &&
                (local != lastReportedHealth || !key.Equals(lastReportedKey) || now >= nextPlaybackReport))
            {
                if (host != null)
                    host.ReportLocalPlayback(key, local);
                if (host != null || guest.ReportLocalPlayback(key, local))
                {
                    lastReportedKey = key;
                    lastReportedHealth = local;
                    nextPlaybackReport = now + PlaybackHealthSnapshot.ReportSeconds;
                }
            }
            if (!alarmWork.SameWork(key))
            {
                ClearPlaybackAlarms();
                alarmWork = key;
            }
            var snapshot = !guestReconnecting && memberPlayback != null && memberPlayback.Key.Equals(key) ? memberPlayback : null;
            bool awaitingTimeline = snapshot == null && memberPlayback != null && memberPlayback.Key.SameWork(key);
            var missingMembers = new HashSet<Guid>(playbackAlarms.Keys);
            var active = new List<MemberRow>();
            var attention = new List<MemberRow>();
            foreach (var row in memberRows)
            {
                var entry = snapshot == null ? null : Array.Find(snapshot.Entries, report => report.Id == row.Id && now < report.ExpiresAt);
                var health = row.Id == self ? local : entry != null && !row.IsReconnecting ? entry.Health : PlaybackHealth.Unknown;
                if (waitingForFreeSource && health == PlaybackHealth.Missing)
                    health = PlaybackHealth.Idle;
                row.SetPlaybackHealth(health);
                row.SetSourceLabel(sharedSource);
                if (row.Id != self)
                {
                    missingMembers.Remove(row.Id);
                    if (!awaitingTimeline && !row.IsReconnecting && UpdateMemberAlarm(row.Id, health, now))
                    {
                        active.Add(row);
                        attention.Add(row);
                    }
                }
                if (row.IsReconnecting || row.Id == self && waitingForRoomAlignment)
                    attention.Add(row);
            }
            foreach (var departed in missingMembers)
                playbackAlarms.Remove(departed);
            SetPlaybackBadge(attention.FirstOrDefault(), attention.Count);
            UpdatePlaybackNotice(active, now);
        }

        private bool FreeRoomWaitingForSource
        {
            get { return solo == null && IsFreeViewing && !memberRows.Any(row => row.HasCurrentSource); }
        }

        private void UpdateFreeRoomSourcePrompt(bool rosterReceived = false)
        {
            player.SetFreeRoomWaitingForSource(FreeRoomWaitingForSource, rosterReceived);
        }

        private string SharedPlaybackSource()
        {
            if (roomViewing == null || IsFreeViewing)
                return null;
            if (roomViewing.Mode == RoomMode.Cinema)
            {
                var source = roomViewing.Cinema.At(playback.Slot).Source;
                return source.Kind == EpisodeKind.Missing ? "" : source.Label;
            }
            var work = roomViewing.Short.Work;
            return work == null ? "" : work.Platform == ShortPlatform.Douyin ? "抖音" : "B 站";
        }

        private bool UpdateMemberAlarm(Guid member, PlaybackHealth health, double now)
        {
            MemberAlarm alarm;
            playbackAlarms.TryGetValue(member, out alarm);
            if (health == PlaybackHealth.Aligning)
            {
                if (alarm != null)
                    alarm.Health = health;
                return false;
            }
            if (health != PlaybackHealth.Loading && health != PlaybackHealth.Missing && health != PlaybackHealth.Failed)
            {
                playbackAlarms.Remove(member);
                return false;
            }
            if (alarm == null)
                playbackAlarms.Add(member, alarm = new MemberAlarm());
            if (health == PlaybackHealth.Loading && alarm.Health != PlaybackHealth.Loading)
                alarm.LoadStarted = now;
            alarm.Health = health;
            return health != PlaybackHealth.Loading || now - alarm.LoadStarted >= 5;
        }

        private void UpdatePlaybackNotice(List<MemberRow> active, double now)
        {
            var notice = Get<Border>("MemberPlaybackNotice");
            if (active.Count == 0 || now >= noticeUntil)
                notice.Visibility = Visibility.Collapsed;
            var unannounced = active.Where(row => !playbackAlarms[row.Id].Announced).ToArray();
            if (unannounced.Length == 0)
            {
                noticeAfter = 0;
                return;
            }
            if (noticeAfter == 0)
                noticeAfter = now + .45;
            if (now < noticeAfter)
                return;
            foreach (var row in unannounced)
                playbackAlarms[row.Id].Announced = true;
            var first = unannounced[0];
            var health = playbackAlarms[first.Id].Health;
            var text = unannounced.Length > 1 ? first.Name + "等 " + unannounced.Length + " 人播放异常" :
                first.Name + (health == PlaybackHealth.Loading ? "正在加载" : health == PlaybackHealth.Missing ? "缺片" : "打开失败");
            notice.Visibility = Visibility.Visible;
            var label = Get<TextBlock>("MemberPlaybackNoticeText");
            label.Text = text;
            RaiseFeedbackEvent(label, text);
            noticeUntil = now + 4;
            noticeAfter = 0;
        }

        private void SetPlaybackBadge(MemberRow first, int count)
        {
            firstAlertedMember = first;
            var badge = Get<Border>("MemberPlaybackBadge");
            badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            badge.Background = guestReconnecting || waitingForRoomAlignment || first != null && first.IsReconnecting
                ? RoomWarning : Error;
            if (alertedCount == count)
                return;
            alertedCount = count;
            UpdateRoomMemberLabel(memberRows.Length);
        }

        private void UpdateRoomMemberLabel(int count)
        {
            var button = Get<Button>("ShowMembers");
            string label = count == 0 ? "房间" : "房间成员，" + count + " 人";
            if (guestReconnecting)
                label += "，本机继续播放，暂未跟随";
            else if (waitingForRoomAlignment)
                label += "，已重连，正在恢复进度";
            if (alertedCount > 0)
                label += "，" + alertedCount + " 人需要关注";
            AutomationProperties.SetName(button, label);
        }

        public sealed partial class MemberRow
        {
            private PlaybackHealth health;
            public string PlaybackStatus
            {
                get
                {
                    if (IsReconnecting) return "重连中";
                    switch (health)
                    {
                        case PlaybackHealth.Idle:
                        case PlaybackHealth.Following:
                        case PlaybackHealth.Finished:
                            return "";
                        case PlaybackHealth.Loading: return "正在加载";
                        case PlaybackHealth.Aligning: return "正在定位";
                        case PlaybackHealth.WaitingForOffset: return "等待片头";
                        case PlaybackHealth.Missing: return "本机缺片";
                        case PlaybackHealth.Failed: return "打开失败";
                        default: return "";
                    }
                }
            }

            public bool PlaybackFault { get { return !IsReconnecting && (health == PlaybackHealth.Missing || health == PlaybackHealth.Failed); } }
            public bool PlaybackWaiting { get { return IsReconnecting || health == PlaybackHealth.Loading || health == PlaybackHealth.Aligning; } }

            internal void SetPlaybackHealth(PlaybackHealth value)
            {
                if (health == value)
                    return;
                health = value;
                NotifyPlaybackStatus();
            }

            private void NotifyPlaybackStatus()
            {
                Notify("PlaybackStatus");
                Notify("PlaybackFault");
                Notify("PlaybackWaiting");
            }
        }
    }
}
