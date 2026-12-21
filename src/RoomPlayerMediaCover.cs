using System;
using System.Windows;
using System.Windows.Controls;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private enum MediaCoverMode { Message, Home, RoomMissing }

        private MediaCoverMode mediaCoverMode;
        private TextBlock missingEpisodeProgress;
        private Border mediaRuntimeNotice;
        private Style coverLocalStyle, coverBilibiliStyle, coverFallbackStyle;
        private int freeCoverRosterSlot;
        private long lastMissingProgressSecond = -1;
        private bool lastMissingProgressPlaying;

        private void AttachMediaCover()
        {
            missingEpisodeProgress = Find<TextBlock>("MissingEpisodeProgress");
            coverLocalStyle = (Style)cover.FindResource("CoverPrimaryAction");
            coverBilibiliStyle = (Style)cover.FindResource("CoverAction");
            coverFallbackStyle = (Style)cover.FindResource("PlayerButton");
            mediaRuntimeNotice = Find<Border>("WebViewNotice");
            sidebar.IsVisibleChanged += delegate { UpdateEpisodeRecoveryActions(); };
            morePanel.IsVisibleChanged += delegate { UpdateEpisodeRecoveryActions(); };
            mediaRuntimeNotice.IsVisibleChanged += delegate { UpdateEpisodeRecoveryActions(); };
            mediaRuntimeNotice.SizeChanged += delegate { UpdateEpisodeRecoveryActions(); };
            chrome.SizeChanged += delegate
            {
                if (mediaRuntimeNotice.IsVisible)
                    UpdateEpisodeRecoveryActions();
            };
        }

        private void SetMediaCoverMode(MediaCoverMode mode)
        {
            if (mediaCoverMode == mode)
                return;
            mediaCoverMode = mode;
            bool missing = mode == MediaCoverMode.RoomMissing;
            cover.Tag = mode.ToString();
            Find<Border>("MediaEmptyBackdrop").Visibility = mode == MediaCoverMode.Message ? Visibility.Collapsed : Visibility.Visible;
            Find<StackPanel>("EmptyPlayerHome").Visibility = mode == MediaCoverMode.Home ? Visibility.Visible : Visibility.Collapsed;
            Find<StackPanel>("MissingEpisodeDetail").Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("ChooseMissingVideo").Style = missing ? coverLocalStyle : coverFallbackStyle;
            Find<Button>("ChooseMissingBilibili").Style = missing ? coverBilibiliStyle : coverFallbackStyle;
            lastMissingProgressSecond = -1;
        }


        private bool LayoutMediaCover(bool showMissing)
        {
            bool permanent = mediaCoverMode != MediaCoverMode.Message;
            bool showRuntimeNotice = permanent && mediaRuntimeNotice.IsVisible;
            double top = showRuntimeNotice
                ? Math.Max(55, mediaRuntimeNotice.Margin.Top + mediaRuntimeNotice.ActualHeight + 10)
                : 55;
            double bottom = showRuntimeNotice ? 78 : 90;
            double available = showRuntimeNotice ? chrome.ActualHeight - top - bottom : double.PositiveInfinity;
            bool missing = mediaCoverMode == MediaCoverMode.RoomMissing;

            Find<StackPanel>("HomeCoverBrand").Visibility = available < 110 ? Visibility.Collapsed : Visibility.Visible;
            Find<Border>("MissingEpisodeIcon").Visibility = missing && available >= 200 ? Visibility.Visible : Visibility.Collapsed;
            var missingDetail = Find<StackPanel>("MissingEpisodeDetail");
            missingDetail.Margin = new Thickness(0, 0, 0, available < 145 ? 7 : 17);
            Find<TextBlock>("MissingFollowHelp").Visibility = available < 145 ? Visibility.Collapsed : Visibility.Visible;
            cover.Margin = new Thickness(20, top, episodeListVisible && showMissing ? sidebar.Width + 24 : 20, bottom);

            // Temporarily give the active panel or runtime notice the available space.
            return permanent && (sidebar.IsVisible || morePanel.IsVisible || available < (missing ? 96 : 48));
        }

        private void ShowRoomMissingCover()
        {
            ShowMessage("第 " + state.Slot + " 集缺片", offerSelection: true, presentation: MediaCoverMode.RoomMissing);
        }

        private void UpdateMissingEpisodeProgress(double now)
        {
            if (mediaCoverMode != MediaCoverMode.RoomMissing)
                return;
            if (roomSyncStatus != null)
            {
                if (missingEpisodeProgress.Text != roomSyncStatus)
                    missingEpisodeProgress.Text = roomSyncStatus;
                lastMissingProgressSecond = -1;
                return;
            }
            // The cover describes the shared playhead before any personal offset.
            long second = (long)Math.Min(state.PositionAt(now), TimeSpan.MaxValue.TotalSeconds - 1);
            if (second == lastMissingProgressSecond && state.Playing == lastMissingProgressPlaying)
                return;
            lastMissingProgressSecond = second;
            lastMissingProgressPlaying = state.Playing;
            missingEpisodeProgress.Text = "房间进度 " + FormatTime(second, showHours: second >= 3600) +
                (state.Playing ? " · 播放中" : " · 已暂停");
        }
    }
}
