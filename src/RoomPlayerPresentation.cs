using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LibVLCSharp.Shared;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private double videoAspect;
        private Button fitVideoWindow;
        private bool? seekInteractive;

        public Action<bool> EpisodeFullscreenChanging { private get; set; }

        private void InitializePlaybackPresentation()
        {
            fitVideoWindow = Find<Button>("FitVideoWindow");
            fitVideoWindow.Click += delegate
            {
                if (CanFitWindow && windowChrome.FitVideo(videoAspect))
                    CloseMore();
            };
            mainWindow.StateChanged += delegate { UpdateWindowFit(); };
        }

        private void ReadLocalVideoAspect()
        {
            using (var media = player.Media)
            {
                if (media == null)
                    return;
                int selected = player.VideoTrack;
                var tracks = media.Tracks;
                if (tracks == null || selected < 0)
                    return;
                var track = tracks.FirstOrDefault(candidate => candidate.TrackType == TrackType.Video && candidate.Id == selected);
                if (track.TrackType != TrackType.Video)
                    return;
                var format = track.Data.Video;
                if (format.Width == 0 || format.Height == 0)
                    return;

                double aspect = (double)format.Width / format.Height;
                if (format.SarNum > 0 && format.SarDen > 0)
                    aspect *= (double)format.SarNum / format.SarDen;
                videoAspect = format.Orientation >= VideoOrientation.LeftTop ? 1 / aspect : aspect;
            }
        }

        private void ReadWebVideoAspect(int width, int height)
        {
            // The active HTML video reports its intrinsic display size in CSS pixels.
            videoAspect = width > 0 && height > 0 ? (double)width / height : 0;
        }

        private bool CanFitWindow
        {
            get
            {
                return videoAspect > 0 && duration > 0 && !playbackFailed && !windowChrome.Fullscreen &&
                    mainWindow.WindowState == WindowState.Normal && (web == null || !web.Settings) &&
                    (!IsShortVideo || shortForegroundPresented);
            }
        }

        private void UpdateWindowFit()
        {
            fitVideoWindow.IsEnabled = CanFitWindow;
            fitVideoWindow.Visibility = fitVideoWindow.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateSeekScope(bool shortcutsChanged = false)
        {
            bool interactive = slider.IsEnabled;
            string scope = inRoom ? (interactive ? "全房进度" : "当前进度（只读）") : "本机进度";
            if (!shortcutsChanged && AutomationProperties.GetName(slider) == scope && seekInteractive == interactive)
                return;
            AutomationProperties.SetName(slider, scope);
            seekInteractive = interactive;
            slider.ToolTip = interactive
                ? scope + "\n" + Hint(PlayerShortcut.SeekBack, "后退 5 秒") + "\n" + Hint(PlayerShortcut.SeekForward, "前进 5 秒")
                : scope;
        }
    }
}
