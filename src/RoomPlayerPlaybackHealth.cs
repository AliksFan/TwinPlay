using System;
using System.Windows;
using System.Windows.Controls;
using LibVLCSharp.Shared;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private const double WebOpenTimeout = 25;
        private double aligningUntil;
        private bool playbackFailed;
        private PlaybackHealth webHealth;
        private double webHealthAt;
        private bool recoveringEnd;
        private PlaybackHealthKey recoveryWork;

        private void BeginPlaybackAlignment()
        {
            aligningUntil = PlaybackState.Now + 1.5;
            webHealthAt = 0;
        }

        public PlaybackHealth LocalPlaybackHealth(double now)
        {
            if (state == null || !inRoom || holdingForSolo)
                return PlaybackHealth.Unknown;
            var viewing = state.Viewing;
            if (viewing != null && viewing.Mode == RoomMode.Cinema && viewing.CinemaFinished)
                return PlaybackHealth.Finished;
            if (playbackFailed || waitingForWebView)
                return PlaybackHealth.Failed;
            if (web == null && player == null && douyin == null)
            {
                if (IsShortVideo)
                    return viewing.Short.Work == null ? PlaybackHealth.Idle : PlaybackHealth.Loading;
                if (source == null || !source.IsAvailable)
                    return viewing != null && viewing.Mode == RoomMode.Cinema && viewing.CurrentCinemaEntryId == 0
                        ? PlaybackHealth.Idle : PlaybackHealth.Missing;
            }
            if (dragging || web != null && web.Settings)
                return PlaybackHealth.Aligning;
            if (duration <= 0 || IsShortVideo && !shortForegroundPresented)
                return PlaybackHealth.Loading;
            var target = state.PositionAt(now) + PersonalOffset;
            if (atEnd && target >= duration - .85)
                return PlaybackHealth.Finished;
            if (web != null || douyin != null)
            {
                if (now - webHealthAt <= 1.5)
                    return webHealth;
            }
            else if (player != null)
            {
                var current = player.State;
                bool ready = (current == VLCState.Playing || current == VLCState.Paused) && player.VoutCount > 0;
                var health = MeasurePlayback(ready, current == VLCState.Paused, atEnd, target, player.Time / 1000.0);
                if (health != PlaybackHealth.Loading)
                    return health;
            }
            return now < aligningUntil ? PlaybackHealth.Aligning : PlaybackHealth.Loading;
        }

        private PlaybackHealth MeasurePlayback(bool ready, bool paused, bool ended, double target, double position)
        {
            if (!ready)
                return PlaybackHealth.Loading;
            if (ended && target >= duration - .85)
                return PlaybackHealth.Finished;
            bool shouldPlay = state.Playing && target >= 0 && target < duration;
            if (paused != shouldPlay && Math.Abs(position - LocalPosition(target, duration)) <= (shouldPlay ? 1 : .33))
                return target < 0 ? PlaybackHealth.WaitingForOffset : PlaybackHealth.Following;
            return PlaybackHealth.Loading;
        }

        private void ObserveWebPlayback(bool ready, bool paused, bool ended, double target, double position)
        {
            webHealthAt = PlaybackState.Now;
            webHealth = MeasurePlayback(ready, paused, ended, target, position);
            if (webHealth == PlaybackHealth.Loading && webHealthAt < aligningUntil)
                webHealth = PlaybackHealth.Aligning;
            if (webHealth == PlaybackHealth.Following && !paused)
                ObserveRecoveryProgress(position);
        }

        private void ShowPlaybackFailure(string text)
        {
            string prompt = IsShortVideo ? (inRoom ? "本机暂时无法播放本条。" : "本条暂时无法播放。") : text;
            if (playbackFailed && message.Text == prompt && cover.Visibility == Visibility.Visible)
                return;
            if (IsShortVideo && !playbackFailed)
                RoomLog.Write("SHORT_LOCAL_FAILED selection=" + state.Viewing.Short.Selection +
                    " stage=" + (lastShortOpeningStage ?? "navigation") + " url=" + openingShortUrl + " detail=" + text);
            playbackFailed = true;
            ShowMessage(prompt, offerRetry: true);
            if (!IsShortVideo && StartupCinemaSettled != null)
                StartupCinemaSettled("cinema-failed");
        }

        private void RetryCurrentPlayback()
        {
            if (state == null || !playbackFailed)
                return;
            recoveryWork = PlaybackHealthKey.From(state);
            recoveringEnd = true;
            RoomLog.Write("PLAYER_RETRY_LOCAL " + state);
            if (IsShortVideo)
                ReopenCurrentShort(localRetry: true);
            else if (source == null || !source.IsAvailable)
            {
                CloseMedia();
                ShowMissingSource();
            }
            else if (source.IsWeb)
                OpenWeb(source);
            else
                OpenMedia(source.FilePath);
        }

        // Opening and initial seeks can produce an ended sample before any playback.
        // Leave the room's usual end handling armed only after this backend has caught up with time left to play.
        private void ObserveRecoveryProgress(double position)
        {
            if (recoveringEnd && position >= 0 && position < duration - 1.5)
                recoveringEnd = false;
        }
    }
}
